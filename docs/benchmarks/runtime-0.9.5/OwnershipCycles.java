import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.LoadingCache;
import com.sun.management.OperatingSystemMXBean;
import java.lang.management.ManagementFactory;
import java.util.Locale;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicLong;

// Mirror OwnershipCycles.cs for the weighted TTL rate runs.
public final class OwnershipCycles {
    static final int CAPACITY = 65536, SEGMENT = 262144, RAMP = 8192;
    static final int[] LENGTHS = {SEGMENT, SEGMENT, RAMP, SEGMENT - RAMP};
    static final class Key {
        final int id;
        int calls;
        Key(int id) { this.id = id; }
        public int hashCode() { return id; }
    }

    static void operate(LoadingCache<Key, Key> cache, Key[] keys, int first, int end,
                        boolean load, int reads, AtomicLong total) {
        int seed = 738821 + first;
        long hits = 0;
        for (int index = first; index < end; index++) {
            int id = 2 * CAPACITY + index;
            Key key = keys[id];
            if (load) {
                if (cache.get(key) != key) throw new AssertionError("Wrong load");
            } else {
                cache.put(key, key);
            }
            for (int j = 0; j < reads; j++) {
                seed = seed * 1664525 + 1013904223;
                Key recent = keys[id - Math.min(index - first, seed >>> 27)];
                Key result = cache.getIfPresent(recent);
                if (result != null) {
                    if (result != recent) throw new AssertionError("Wrong hit");
                    hits++;
                }
            }
        }
        total.addAndGet(hits);
    }

    public static void main(String[] args) throws Exception {
        int rounds = Integer.parseInt(args[0]), workers = Integer.parseInt(args[1]);
        boolean load = switch (args[2]) {
            case "load" -> true;
            case "put" -> false;
            default -> throw new IllegalArgumentException("Expected load or put");
        };
        int reads = Integer.parseInt(args[3]);
        boolean inline = switch (args[4]) {
            case "direct" -> true;
            case "default" -> false;
            default -> throw new IllegalArgumentException("Expected direct or default");
        };
        if (workers < 2 || workers > 64 || reads < 0 || reads > 7)
            throw new IllegalArgumentException();
        var process = (OperatingSystemMXBean) ManagementFactory.getOperatingSystemMXBean();
        Key[] keys = new Key[2 * CAPACITY + 3 * SEGMENT];
        for (int i = 0; i < keys.length; i++) keys[i] = new Key(i);
        System.err.println(Runtime.version());
        System.out.println("round,phase,adds,reads,ns,cpu,hits,endCount,cleanupUs");
        for (int round = 0; round < rounds; round++) {
            var builder = Caffeine.newBuilder().maximumWeight(2L * CAPACITY)
                .weigher((Key k, Key v) -> 2).expireAfterWrite(1, TimeUnit.HOURS).recordStats();
            if (inline) builder.executor(Runnable::run);
            LoadingCache<Key, Key> cache = builder.build(k -> {
                k.calls++;
                return k;
            });
            for (int i = 0; i < 2 * CAPACITY; i++) cache.put(keys[i], keys[i]);
            cache.cleanUp();
            var ready = new CountDownLatch(workers);
            var more = new CountDownLatch(1);
            var finish = new CountDownLatch(workers);
            var stop = new CountDownLatch(1);
            var total = new AtomicLong();
            var crew = new FutureTask<?>[workers];
            for (int worker = 0; worker < workers; worker++) {
                int first = SEGMENT + worker * SEGMENT / workers;
                int end = SEGMENT + (worker + 1) * SEGMENT / workers;
                crew[worker] = new FutureTask<Void>(() -> {
                    ready.countDown();
                    more.await();
                    try {
                        operate(cache, keys, first, end, load, reads, total);
                    } finally {
                        finish.countDown();
                    }
                    stop.await();
                    return null;
                });
                Thread.ofPlatform().daemon(true).start(crew[worker]);
            }
            ready.await();
            int from = 0;
            double[] elapsed = new double[4], cpu = new double[4];
            long[] hits = new long[4], count = new long[4];
            double cleanupUs = 0;
            for (int step = 0; step < LENGTHS.length; step++) {
                int end = from + LENGTHS[step];
                long previous = total.get();
                long before = process.getProcessCpuTime();
                long start = System.nanoTime();
                if (step == 1) {
                    more.countDown();
                    finish.await();
                } else {
                    operate(cache, keys, from, end, load, reads, total);
                }
                if (step == 3) {
                    long mark = System.nanoTime();
                    cache.cleanUp();
                    cleanupUs = (System.nanoTime() - mark) / 1e3;
                }
                double units = LENGTHS[step] * (1d + reads);
                elapsed[step] = (System.nanoTime() - start) / units;
                cpu[step] = (process.getProcessCpuTime() - before) / units;
                hits[step] = total.get() - previous;
                count[step] = cache.estimatedSize();
                from = end;
            }
            stop.countDown();
            for (var task : crew) task.get();
            var stats = cache.stats();
            int loads = load ? 3 * SEGMENT : 0;
            if (stats.hitCount() != total.get()
                || stats.missCount() != loads + 3 * SEGMENT * reads - total.get()
                || stats.loadCount() != loads || stats.loadSuccessCount() != loads
                || stats.evictionCount() != CAPACITY + 3 * SEGMENT
                || count[3] != CAPACITY
                || cache.policy().eviction().orElseThrow().weightedSize().orElseThrow() != 2L * CAPACITY)
                throw new AssertionError(stats + " size " + count[3]);
            for (int i = 2 * CAPACITY; i < keys.length; i++) {
                if (keys[i].calls != (load ? 1 : 0)) throw new AssertionError("Backend count");
                keys[i].calls = 0;
            }
            for (int i = 0; i < LENGTHS.length; i++) {
                System.out.printf(Locale.ROOT, "%d,%d,%d,%d,%.4f,%.4f,%d,%d,%.4f%n",
                    round, i, LENGTHS[i], reads, elapsed[i], cpu[i], hits[i], count[i],
                    i == 3 ? cleanupUs : 0);
            }
        }
    }
}
