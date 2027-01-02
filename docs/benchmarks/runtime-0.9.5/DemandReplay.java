import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.Expiry;
import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.time.Duration;

public final class DemandReplay {
    private static final long TEN_MINUTES = Duration.ofMinutes(10).toNanos();

    // Strings in this trace have an ASCII byte length of at most 10.
    private static String text(DataInputStream in) throws IOException {
        int size = in.readUnsignedByte();
        if (size < 1 || size > 10) throw new IOException("Unexpected label length.");
        return new String(in.readNBytes(size), StandardCharsets.US_ASCII);
    }

    private static int[] keys(DataInputStream in, int length) throws IOException {
        byte[] bytes = in.readNBytes(4 * length);
        int[] a = new int[length];
        ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN).asIntBuffer().get(a);
        return a;
    }

    private static Cache<Integer, Integer> build(String profile, int n, boolean direct) {
        var b = Caffeine.newBuilder().recordStats();
        if (direct) b.executor(Runnable::run);
        if (profile.equals("both")) b.expireAfterWrite(Duration.ofHours(1));
        else b.expireAfter(new Expiry<Object, Object>() {
            public long expireAfterCreate(Object k, Object v, long now) { return TEN_MINUTES; }
            public long expireAfterRead(Object k, Object v, long now, long remaining) {
                return TEN_MINUTES;
            }
            public long expireAfterUpdate(Object k, Object v, long now, long remaining) {
                return TEN_MINUTES;
            }
        });
        if (profile.equals("var")) return b.maximumSize(n).build();
        return b.maximumWeight(5L * n / 2)
                .weigher((Integer k, Integer v) -> 1 + (k & 3)).build();
    }

    private static int request(Cache<Integer, Integer> cache, int k) {
        var value = cache.getIfPresent(k);
        if (value != null) {
            if (value != k) throw new AssertionError("Wrong mapping.");
            return 0;
        }
        cache.put(k, k);
        return 1;
    }

    private static void run(DataInputStream in, boolean direct) throws IOException {
        var profile = text(in);
        var trace = text(in);
        var params = keys(in, 4);
        int seed = params[0], n = params[1], passes = params[2], pressure = params[3];
        if (n < 1 || n > 65536 || passes <= 0 || passes > 32 || (pressure != 2 && pressure != 8))
            throw new IOException("Unexpected trace size.");
        int[] residents = keys(in, n);
        int[] training = keys(in, passes * n);
        int[] before = keys(in, pressure * n);
        int[] after = keys(in, 4 * n);

        var cache = build(profile, n, direct);
        var policy = cache.policy();
        for (int i = 0; i < n; i++) cache.put(i, i);
        cache.cleanUp();
        if (cache.estimatedSize() != n) throw new AssertionError("Cold seed.");
        for (int k : training) {
            var value = cache.getIfPresent(k);
            if (value == null || value != k) throw new AssertionError("Training miss.");
        }
        if (cache.stats().hitCount() != training.length) throw new AssertionError("Hits.");
        int early = 0, late = 0, last = 0, retained = 0;
        boolean weighted = !profile.equals("var");
        long limit = weighted ? 5L * n / 2 : n;
        long added = limit;
        for (int k : before) {
            int missed = request(cache, k);
            early += missed;
            if (missed != 0) added += weighted ? 1 + (k & 3) : 1;
        }
        long turnCharge = added - cache.stats().evictionWeight();
        long atTurn = cache.estimatedSize();
        for (int i = 0; i < n / 2; i++) {
            int k = residents[i];
            var value = policy.getIfPresentQuietly(k);
            if (value != null) {
                if (value != k) throw new AssertionError("Retained mapping.");
                retained++;
            }
        }
        for (int i = 0; i < after.length; i++) {
            int missed = request(cache, after[i]);
            late += missed;
            if (missed != 0) added += weighted ? 1 + (after[i] & 3) : 1;
            if (i >= 2 * n) last += missed;
        }
        long pendingCharge = added - cache.stats().evictionWeight();
        long pending = cache.estimatedSize();
        cache.cleanUp();
        long count = cache.estimatedSize();
        long weight = policy.eviction().orElseThrow().weightedSize().orElse(count);
        var stats = cache.stats();
        if (weight > limit || added - stats.evictionWeight() != weight || count > 2 * n
                || stats.missCount() != early + late
                || stats.requestCount() != (long) (passes + pressure + 4) * n
                || n + early + late != count + stats.evictionCount())
            throw new AssertionError("Accounting or occupancy mismatch.");
        System.out.printf("%s,%s,%d,%d,%d,%d,%d,%d,%d,%d,%d,%d,%d,%d,%d,%d%n", profile, trace,
                seed, n, passes, pressure, early, late, last, retained, atTurn, pending,
                count, weight, turnCharge, pendingCharge);
    }

    public static void main(String[] args) throws IOException {
        System.out.println("profile,trace,seed,n,passes,pressure,early,late,last,retained,"
                + "atTurn,pending,count,weight,turnCharge,pendingCharge");
        try (var in = new DataInputStream(new BufferedInputStream(
                Files.newInputStream(Path.of(args[0]))))) {
            boolean direct = Boolean.getBoolean("inline");
            while (in.available() > 0) run(in, direct);
        }
    }
}
