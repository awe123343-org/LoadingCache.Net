import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import com.sun.management.OperatingSystemMXBean;
import com.sun.management.ThreadMXBean;
import java.lang.management.ManagementFactory;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;

public final class GrowthStress {
    private record Key(int id) {
        public int hashCode() { return id * 0x9e3779b9; }
    }

    private static double micros(long[] times, double p) {
        return times[(int) Math.ceil(p * times.length) - 1] / 1_000.0;
    }

    private static long over(long[] times, int micros) {
        return Arrays.stream(times).filter(t -> t > 1_000L * micros).count();
    }

    public static void main(String[] args) throws InterruptedException {
        Locale.setDefault(Locale.ROOT);
        int n = Integer.parseInt(args[0]);
        int workers = Integer.parseInt(args[1]);
        int rounds = Integer.parseInt(args[2]);
        if (workers < 1 || workers > n || rounds < 1) throw new IllegalArgumentException();
        var cpu = ManagementFactory.getPlatformMXBean(OperatingSystemMXBean.class);
        var memory = ManagementFactory.getPlatformMXBean(ThreadMXBean.class);
        if (!memory.isThreadAllocatedMemoryEnabled() || cpu.getProcessCpuTime() < 0)
            throw new IllegalStateException("Process diagnostics unavailable");
        System.err.println(Runtime.version());
        var keys = new Key[n];
        Arrays.setAll(keys, Key::new);
        long[] times = new long[n];
        System.out.println("round,count,workers,ns,cpu,bytes,ms,p99,p999,p9999,max,over100,over1ms,over10ms,gc,checks");
        for (int round = 0; round < rounds; round++) {
            Cache<Key, Key> cache = Caffeine.newBuilder().maximumWeight(2L * n)
                .weigher((key, value) -> 2).recordStats().build();
            var ready = new CountDownLatch(workers);
            var start = new CountDownLatch(1);
            var error = new AtomicReference<Throwable>();
            var checks = new AtomicInteger();
            Thread[] threads = new Thread[workers];
            for (int worker = 0; worker < workers; worker++) {
                int from = (int) ((long) n * worker / workers);
                int to = (int) ((long) n * (worker + 1) / workers);
                threads[worker] = new Thread(() -> {
                    int hits = 0;
                    try {
                        ready.countDown();
                        start.await();
                        for (int i = from; i < to; i++) {
                            long begin = System.nanoTime();
                            Key key = keys[i];
                            cache.put(key, key);
                            times[i] = System.nanoTime() - begin;
                            if ((i & 31) == 0) {
                                Key check = keys[from + ((i - from) >> 1)];
                                if (cache.getIfPresent(check) != check) throw new IllegalStateException();
                                hits++;
                            }
                        }
                        checks.addAndGet(hits);
                    } catch (Throwable failure) {
                        error.compareAndSet(null, failure);
                    }
                });
            }
            System.gc();
            for (Thread t : threads) t.start();
            ready.await();
            long bytes = memory.getTotalThreadAllocatedBytes();
            long processor = cpu.getProcessCpuTime();
            long begin = System.nanoTime();
            start.countDown();
            for (Thread t : threads) t.join();
            cache.cleanUp();
            long elapsed = System.nanoTime() - begin;
            processor = cpu.getProcessCpuTime() - processor;
            bytes = memory.getTotalThreadAllocatedBytes() - bytes;
            if (error.get() != null) throw new IllegalStateException(error.get());
            if (cache.estimatedSize() != n || cache.stats().missCount() != 0)
                throw new IllegalStateException("Incorrect population");
            for (Key key : keys)
                if (cache.getIfPresent(key) != key) throw new IllegalStateException("Lost key");
            Arrays.sort(times);
            System.out.printf("%d,%d,%d,%.2f,%.2f,%.2f,%.2f,%.2f,%.2f,%.2f,%.2f,%d,%d,%d,,%d%n",
                round, n, workers, (double) elapsed / n, (double) processor / n, (double) bytes / n,
                elapsed / 1e6, micros(times, .99), micros(times, .999), micros(times, .9999),
                micros(times, 1), over(times, 100), over(times, 1000), over(times, 10000), checks.get());
        }
    }
}
