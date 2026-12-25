import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.LoadingCache;
import com.sun.management.OperatingSystemMXBean;
import java.lang.management.ManagementFactory;
import java.lang.ref.Reference;
import java.time.Duration;
import java.util.Locale;

public final class WindowControl {
    private static final int CAPACITY = 65_536;
    private static final int LENGTH = 524_288;
    private static final int WARMUPS = 6;
    private static final int ROUNDS = WARMUPS + 8;

    private static final class Key {
        private final int id;
        private int calls;

        Key(int id) {
            this.id = id;
        }

        @Override
        public int hashCode() {
            return id;
        }
    }

    private static LoadingCache<Key, Key> seed(boolean direct) {
        var builder = Caffeine.newBuilder()
                .maximumSize(CAPACITY)
                .expireAfterWrite(Duration.ofHours(1))
                .recordStats();
        if (direct) {
            builder.executor(Runnable::run);
        }
        LoadingCache<Key, Key> cache = builder.build((Key key) -> {
            key.calls++;
            return key;
        });
        for (int k = 0; k < 2 * CAPACITY; k++) {
            var key = new Key(~k);
            cache.put(key, key);
        }
        cache.cleanUp();
        return cache;
    }

    public static void main(String[] args) {
        boolean continuous = switch (args[0]) {
            case "fresh" -> false;
            case "continuous" -> true;
            default -> throw new IllegalArgumentException("Choose fresh or continuous.");
        };
        Key[] keys = switch (args[1]) {
            case "retained" -> new Key[LENGTH * ROUNDS];
            case "streaming" -> null;
            default -> throw new IllegalArgumentException("Choose retained or streaming.");
        };
        if (keys != null) {
            for (int i = 0; i < keys.length; i++) {
                keys[i] = new Key(i);
            }
        }
        boolean direct = switch (args[2]) {
            case "default" -> false;
            case "direct" -> true;
            default -> throw new IllegalArgumentException("Choose default or direct.");
        };
        var os = (OperatingSystemMXBean) ManagementFactory.getOperatingSystemMXBean();
        LoadingCache<Key, Key> cache = null;
        System.out.println("round,warmup,ns,cpuNs");
        for (int i = 0; i < ROUNDS; i++) {
            if (!continuous || cache == null) {
                cache = seed(direct);
            }
            var before = cache.stats();
            if (cache.estimatedSize() != CAPACITY) {
                throw new IllegalStateException("Incorrect starting size.");
            }
            int begin = i * LENGTH;
            int end = begin + LENGTH;
            long cpu = os.getProcessCpuTime();
            long start = System.nanoTime();
            if (keys != null) {
                for (int j = begin; j < end; j++) {
                    Key key = keys[j];
                    if (cache.get(key) != key) {
                        throw new IllegalStateException("Incorrect value.");
                    }
                }
            } else {
                for (int j = begin; j < end; j++) {
                    Key key = new Key(j);
                    if (cache.get(key) != key || key.calls != 1) {
                        throw new IllegalStateException("Incorrect value or loader count.");
                    }
                }
            }
            cache.cleanUp();
            long elapsed = System.nanoTime() - start;
            cpu = os.getProcessCpuTime() - cpu;
            var delta = cache.stats().minus(before);
            if (cache.estimatedSize() != CAPACITY
                    || cache.asMap().size() != CAPACITY
                    || delta.hitCount() != 0
                    || delta.missCount() != LENGTH
                    || delta.loadSuccessCount() != LENGTH
                    || delta.loadFailureCount() != 0
                    || delta.evictionCount() != LENGTH) {
                throw new IllegalStateException("Invalid sample.");
            }
            if (keys != null) {
                for (int j = begin; j < end; j++) {
                    if (keys[j].calls != 1) {
                        throw new IllegalStateException("Incorrect loader count.");
                    }
                }
            }
            System.out.printf(Locale.ROOT, "%d,%b,%.5f,%.5f%n",
                    i, i < WARMUPS, (double) elapsed / LENGTH, (double) cpu / LENGTH);
        }
        Reference.reachabilityFence(keys);
    }
}
