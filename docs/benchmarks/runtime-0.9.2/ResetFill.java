import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import com.sun.management.ThreadMXBean;
import java.lang.management.ManagementFactory;
import java.time.Duration;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.ForkJoinPool;
import java.util.concurrent.TimeUnit;

// The aggregate weight stays below the limit even on the full mapping set.
public final class ResetFill {
    record Key(int id) {
        @Override public int hashCode() { return id; }
    }

    static void settle(Cache<Key, Key> cache, int count) {
        if (!ForkJoinPool.commonPool().awaitQuiescence(10, TimeUnit.SECONDS)) throw new IllegalStateException();
        cache.cleanUp();
        if (cache.estimatedSize() != count) throw new IllegalStateException();
    }

    public static void main(String[] args) {
        Locale.setDefault(Locale.ROOT);
        System.err.println(Runtime.version());
        int n = Integer.parseInt(args[0]), rounds = Integer.parseInt(args[1]);
        if (n <= 0 || rounds <= 0 || args.length < 3) throw new IllegalArgumentException();
        int iterations = Math.max(1, 65536 / n);
        var keys = new Key[n];
        Arrays.setAll(keys, Key::new);
        var memory = ManagementFactory.getPlatformMXBean(ThreadMXBean.class);
        if (memory.getCurrentThreadAllocatedBytes() < 0) throw new IllegalStateException();
        System.out.println("mode,n,round,ns,bytes");
        for (int mode = 2; mode < args.length; mode++) {
            var builder = Caffeine.newBuilder().recordStats();
            switch (args[mode]) {
                case "weight" -> builder.maximumWeight(n * 2L).weigher((Key k, Key v) -> k.id() % 4);
                case "ttl" -> builder.maximumSize(n).expireAfterWrite(Duration.ofHours(1));
                case "plain" -> builder.maximumSize(n);
                default -> throw new IllegalArgumentException(args[mode]);
            }
            Cache<Key, Key> cache = builder.build();
            for (int r = 0; r < rounds; r++) {
                long time = 0, alloc = 0;
                for (int i = 0; i < iterations; i++) {
                    for (var k : keys) cache.put(k, k);
                    for (int j = 0; j < n; j += 3)
                        if (cache.getIfPresent(keys[j]) != keys[j]) throw new IllegalStateException();
                    settle(cache, n);

                    long bytes = memory.getCurrentThreadAllocatedBytes();
                    long start = System.nanoTime();
                    cache.invalidateAll();
                    time += System.nanoTime() - start;
                    alloc += memory.getCurrentThreadAllocatedBytes() - bytes;

                    settle(cache, 0);
                }
                System.out.printf("%s,%d,%d,%.3f,%.2f%n", args[mode], n, r,
                    time / (double)iterations / n, alloc / (double)iterations);
            }
        }
    }
}
