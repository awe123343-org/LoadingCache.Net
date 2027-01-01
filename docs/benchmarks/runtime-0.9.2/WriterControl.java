import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.LoadingCache;
import com.github.benmanes.caffeine.cache.stats.CacheStats;
import com.sun.management.OperatingSystemMXBean;
import com.sun.management.ThreadMXBean;
import java.lang.management.ManagementFactory;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.atomic.AtomicLong;
import java.util.concurrent.atomic.AtomicReference;

// Mirror WriterControl.cs. Both timestamp every get and retain the slowest
// 8,192 observations of each round. Diagnostics only, not a throughput test.
public final class WriterControl {
    private static final int CAPACITY = 65_536;
    private static final int LENGTH = 524_288;
    private static final int ROUNDS = 14;

    private static final class Key {}

    public static void main(String[] args) throws Exception {
        Locale.setDefault(Locale.ROOT);
        int workers = Integer.parseInt(args[0]);
        String mode = args[1];
        String prefix = args[2];
        boolean direct = switch (args[3]) {
            case "direct" -> true;
            case "default" -> false;
            default -> throw new IllegalArgumentException("Expected direct or default.");
        };
        if (workers < 1 || workers > 128) throw new IllegalArgumentException("Expected 1 to 128 workers.");
        System.err.println(Runtime.version());
        System.err.println(1_000_000_000L);
        System.err.println("executor=" + args[3] + " processors=" + Runtime.getRuntime().availableProcessors());
        var callbacks = new AtomicLong();
        var builder = Caffeine.newBuilder().recordStats();
        switch (mode) {
            case "weight", "weight-ttl" -> builder.maximumWeight(2L * CAPACITY).weigher((key, value) -> 2);
            case "plain" -> builder.maximumSize(CAPACITY);
            case "listener" -> builder.maximumSize(CAPACITY)
                .evictionListener((key, value, cause) -> callbacks.incrementAndGet());
            default -> throw new IllegalArgumentException("Expected weight, weight-ttl, plain or listener.");
        }
        if (mode.equals("weight-ttl")) builder.expireAfterWrite(java.time.Duration.ofMinutes(20));
        if (direct) builder.executor(Runnable::run);
        LoadingCache<Key, Key> cache = builder.build(key -> key);
        var process = ManagementFactory.getPlatformMXBean(OperatingSystemMXBean.class);
        var memory = ManagementFactory.getPlatformMXBean(ThreadMXBean.class);
        if (!memory.isThreadAllocatedMemoryEnabled() || process.getProcessCpuTime() < 0)
            throw new IllegalStateException("Missing process measurements.");
        for (int i = 0; i < 2 * CAPACITY; i++) {
            var key = new Key();
            cache.put(key, key);
        }
        cache.cleanUp();
        if (callbacks.get() != (mode.equals("listener") ? CAPACITY : 0))
            throw new IllegalStateException("Wrong prefill listener count.");
        var eviction = cache.policy().eviction().orElseThrow();
        long[] ticks = new long[LENGTH];
        long[] peaks = new long[workers];
        System.out.println("round,ns,cpuNs,bytes,peak,p99us,p999us,p9999us,over1ms");
        for (int round = 0; round < ROUNDS; round++) {
            var ready = new CountDownLatch(workers);
            var start = new CountDownLatch(1);
            var error = new AtomicReference<Throwable>();
            Thread[] threads = new Thread[workers];
            for (int w = 0; w < workers; w++) {
                int worker = w;
                threads[w] = new Thread(() -> {
                    int from = worker * LENGTH / workers;
                    int to = (worker + 1) * LENGTH / workers;
                    long peak = 0;
                    ready.countDown();
                    try {
                        start.await();
                        for (int i = from; i < to; i++) {
                            var key = new Key();
                            long begin = System.nanoTime();
                            var value = cache.get(key);
                            ticks[i] = System.nanoTime() - begin;
                            if (key != value) throw new IllegalStateException("Wrong value.");
                            if ((i & 1023) == 0) peak = Math.max(peak, cache.estimatedSize());
                        }
                        peaks[worker] = peak;
                    } catch (Throwable t) {
                        error.compareAndSet(null, t);
                    }
                });
                threads[w].start();
            }
            ready.await();
            CacheStats before = cache.stats();
            long delivered = callbacks.get();
            long allocated = memory.getTotalThreadAllocatedBytes();
            long cpu = process.getProcessCpuTime();
            long begin = System.nanoTime();
            start.countDown();
            for (var thread : threads) thread.join();
            cache.cleanUp();
            double ns = (System.nanoTime() - begin) / (double) LENGTH;
            double cpuNs = (process.getProcessCpuTime() - cpu) / (double) LENGTH;
            double bytes = (memory.getTotalThreadAllocatedBytes() - allocated) / (double) LENGTH;
            CacheStats delta = cache.stats().minus(before);
            if (error.get() != null) throw new IllegalStateException(error.get());
            if (cache.estimatedSize() != CAPACITY
                    || eviction.weightedSize().orElse(CAPACITY) != (mode.startsWith("weight") ? 2L : 1L) * CAPACITY
                    || delta.missCount() != LENGTH || delta.hitCount() != 0
                    || delta.loadSuccessCount() != LENGTH || delta.loadFailureCount() != 0
                    || delta.evictionCount() != LENGTH
                    || callbacks.get() - delivered != (mode.equals("listener") ? LENGTH : 0)
                    || ns <= 0 || cpuNs <= 0 || bytes <= 0)
                throw new IllegalStateException("Invalid window " + round + " " + delta
                    + " residents=" + cache.estimatedSize() + " callbacks=" + (callbacks.get() - delivered));
            Arrays.sort(ticks);
            var buf = ByteBuffer.allocate(Long.BYTES * 8192).order(ByteOrder.nativeOrder());
            buf.asLongBuffer().put(ticks, LENGTH - 8192, 8192);
            Files.write(Path.of(prefix + "-" + round + ".bin"), buf.array());
            long over = Arrays.stream(ticks).filter(t -> t > 1_000_000).count();
            System.out.printf("%d,%.3f,%.3f,%.3f,%d,%.3f,%.3f,%.3f,%d%n",
                round, ns, cpuNs, bytes, Arrays.stream(peaks).max().orElseThrow(),
                micros(ticks, .99), micros(ticks, .999), micros(ticks, .9999), over);
        }
    }

    private static double micros(long[] times, double p) {
        return times[(int) ((LENGTH - 1) * p)] / 1000.0;
    }
}
