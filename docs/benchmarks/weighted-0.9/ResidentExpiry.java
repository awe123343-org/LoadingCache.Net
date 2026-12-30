
import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.Expiry;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicLong;

public final class ResidentExpiry {
    static final int OPERATIONS = 1 << 20;
    static final long SECOND = TimeUnit.SECONDS.toNanos(1);
    record Key(int id) {}
    static final class Rules implements Expiry<Key,Key> {
        long next = 10 * SECOND;
        public long expireAfterCreate(Key key, Key value, long now) { return 10 * SECOND; }
        public long expireAfterUpdate(Key key, Key value, long now, long left) { return next; }
        public long expireAfterRead(Key key, Key value, long now, long left) { return next; }
    }

    public static void main(String[] args) {
        int size = Integer.parseInt(args[0]);
        int rounds = Integer.parseInt(args[2]);
        if (size <= 0 || OPERATIONS % size != 0) throw new IllegalArgumentException();
        int mode = switch (args[1]) {
            case "renew" -> 0;
            case "edit" -> 1;
            case "read" -> 2;
            case "set" -> 3;
            case "explicit" -> 4;
            default -> throw new IllegalArgumentException("Expected renew, edit, read, set or explicit.");
        };
        var keys = new Key[size];
        Arrays.setAll(keys, Key::new);
        var first = new Key[size];
        var second = new Key[size];
        Arrays.setAll(first, i -> new Key(size + i));
        Arrays.setAll(second, i -> new Key(2 * size + i));
        System.err.println(Runtime.version());
        System.out.println("round,ns,allocated,count,hits,finalSeconds");
        for (int round = 0; round < rounds; round++) {
            var clock = new AtomicLong();
            var expiry = new Rules();
            var cache = Caffeine.newBuilder().maximumSize(size).ticker(clock::get)
                .expireAfter(expiry).recordStats().build();
            var view = cache.policy().expireVariably().orElseThrow();
            for (var key : keys) cache.put(key, key);
            cache.cleanUp();
            var expected = keys;
            long start = System.nanoTime();
            for (int pass = 0; pass < OPERATIONS / size; pass++) {
                clock.addAndGet(SECOND);
                expiry.next = (mode == 1 || mode == 3 || mode == 4) && pass % 2 == 0 ? 20 * SECOND : 10 * SECOND;
                if (mode == 2) {
                    for (var key : keys)
                        if (cache.getIfPresent(key) != key)
                            throw new IllegalStateException("Read missed a live resident.");
                } else if (mode == 3) {
                    for (var key : keys)
                        view.setExpiresAfter(key, expiry.next, TimeUnit.NANOSECONDS);
                } else {
                    expected = pass % 2 == 0 ? first : second;
                    for (int i = 0; i < size; i++) {
                        if (mode == 4) view.put(keys[i], expected[i], expiry.next, TimeUnit.NANOSECONDS);
                        else cache.put(keys[i], expected[i]);
                    }
                }
            }
            cache.cleanUp();
            double ns = (System.nanoTime() - start) / (double) OPERATIONS;
            for (var key : keys)
                if (view.getExpiresAfter(key, TimeUnit.NANOSECONDS).orElseThrow() != expiry.next
                        || cache.policy().getIfPresentQuietly(key) != expected[key.id()])
                    throw new IllegalStateException("Stale deadline.");
            var stats = cache.stats();
            if (stats.missCount() != 0 || stats.hitCount() != (mode == 2 ? OPERATIONS : 0)
                    || cache.estimatedSize() != size)
                throw new IllegalStateException("Accounting mismatch.");
            System.out.printf(Locale.ROOT,"%d,%.3f,,%d,%d,%d%n", round, ns, size, stats.hitCount(), expiry.next / SECOND);
            clock.addAndGet(expiry.next);
            cache.cleanUp();
            for (var key : keys)
                if (cache.policy().getIfPresentQuietly(key) != null)
                    throw new IllegalStateException("Deadline was lost.");
        }
    }
}
