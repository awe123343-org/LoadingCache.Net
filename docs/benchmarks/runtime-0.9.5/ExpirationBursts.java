import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.Expiry;
import com.github.benmanes.caffeine.cache.LoadingCache;
import com.sun.management.OperatingSystemMXBean;
import java.lang.management.ManagementFactory;
import java.time.Duration;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.CyclicBarrier;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicLong;

public final class ExpirationBursts {
    static final class Item {
        final int id;
        Item(int id) { this.id = id; }
    }
    static final class Rules implements Expiry<Item, Item> {
        public long expireAfterCreate(Item k, Item v, long now) {
            return TimeUnit.SECONDS.toNanos(4);
        }
        public long expireAfterUpdate(Item k, Item v, long now, long current) {
            return TimeUnit.SECONDS.toNanos(4);
        }
        public long expireAfterRead(Item k, Item v, long now, long current) {
            return current;
        }
    }

    static double percentile(long[] ticks, double p) {
        return ticks[(int) Math.ceil(ticks.length * p) - 1] / 1000.0;
    }
    static int over(long[] ticks, int us) {
        int count = 0;
        for (long t : ticks) if (t > 1000L * us) count++;
        return count;
    }
    static int offset(int worker, int width, int workers) {
        return (int) ((long) worker * width / workers);
    }
    public static void main(String[] args) throws Exception {
        Locale.setDefault(Locale.ROOT);
        if ((args.length != 6 && (args.length != 7 || !args[6].equals("direct")))
                || !(args[4].equals("load") || args[4].equals("put")))
            throw new IllegalArgumentException("Expected capacity waves rounds ttl|tti|var|wttl|wtti|wvar load|put workers [direct].");
        int capacity = Integer.parseInt(args[0]);
        int waves = Integer.parseInt(args[1]);
        int rounds = Integer.parseInt(args[2]);
        if (capacity <= 0 || capacity % 4 != 0 || rounds < 1 || waves < 1 || capacity > Integer.MAX_VALUE / 2)
            throw new IllegalArgumentException("Invalid dimensions.");
        String kind = args[3];
        boolean load = args[4].equals("load");
        int width = capacity / 4;
        int workers = Integer.parseInt(args[5]);
        if (workers < 1 || workers > width) throw new IllegalArgumentException("Invalid writer count.");
        int calls = Math.multiplyExact(width, waves);
        Item[] keys = new Item[Math.addExact(capacity, calls)];
        for (int i = 0; i < keys.length; i++) keys[i] = new Item(i);
        long[] ticks = new long[calls];
        long[] first = new long[waves];
        var process = (OperatingSystemMXBean) ManagementFactory.getOperatingSystemMXBean();
        System.err.println(Runtime.version());
        System.out.println("round,ns,cpu,bytes,expirations,victims,residents,cleanupUs,waveUs,p99,p999,p9999,p99999,over10,over50,over100,over1ms,maxUs,gcMs,missing");
        for (int round = 0; round < rounds; round++) {
            var clock = new AtomicLong();
            var builder = Caffeine.newBuilder().recordStats().ticker(() -> TimeUnit.SECONDS.toNanos(clock.get()));
            if (args.length == 7) builder.executor(Runnable::run);
            if (kind.startsWith("w"))
                builder.maximumWeight(capacity * 2L).weigher((Item k, Item v) -> 2);
            else builder.maximumSize(capacity);
            switch (kind.replaceFirst("^w", "")) {
                case "ttl" -> builder.expireAfterWrite(Duration.ofSeconds(4));
                case "tti" -> builder.expireAfterAccess(Duration.ofSeconds(4));
                case "var" -> builder.expireAfter(new Rules());
                default -> throw new IllegalArgumentException(kind);
            }
            LoadingCache<Item, Item> cache = builder.build((Item k) -> k);
            for (int j = 0; j < 4; j++) {
                clock.set(j);
                for (int i = j * width; i < (j + 1) * width; i++) cache.put(keys[i], keys[i]);
            }
            cache.cleanUp();
            if (cache.estimatedSize() != capacity) throw new AssertionError("Incomplete prefill");
            var next = workers > 1 ? new CyclicBarrier(workers, clock::incrementAndGet) : null;
            class Writer {
                void run(int worker) throws Exception {
                    int low = offset(worker, width, workers);
                    int high = offset(worker + 1, width, workers);
                    for (int w = 0; w < waves; w++) {
                        if (next == null) clock.set(4L + w);
                        else next.await(30, TimeUnit.SECONDS);
                        int end = w * width + high;
                        for (int i = w * width + low; i < end; i++) {
                            Item key = keys[capacity + i];
                            long before = System.nanoTime();
                            if (load) {
                                if (cache.get(key) != key) throw new AssertionError("Incorrect load");
                            } else cache.put(key, key);
                            ticks[i] = System.nanoTime() - before;
                        }
                    }
                }
            }
            var writer = new Writer();
            var ready = new CountDownLatch(workers - 1);
            var startSignal = new CountDownLatch(1);
            var threads = new ArrayList<Thread>();
            var tasks = new ArrayList<FutureTask<Void>>();
            for (int i = 1; i < workers; i++) {
                int worker = i;
                var task = new FutureTask<Void>(() -> {
                    ready.countDown();
                    startSignal.await();
                    writer.run(worker);
                    return null;
                });
                tasks.add(task);
                threads.add(Thread.ofPlatform().start(task));
            }
            ready.await();
            long cpu = process.getProcessCpuTime();
            long start = System.nanoTime();
            startSignal.countDown();
            writer.run(0);
            for (var thread : threads) thread.join();
            for (var task : tasks) task.get();
            long cleanup = System.nanoTime();
            cache.cleanUp();
            long stop = System.nanoTime();
            cpu = process.getProcessCpuTime() - cpu;
            if (cache.stats().loadSuccessCount() != (load ? calls : 0))
                throw new AssertionError("Inconsistent completion");
            long count = cache.estimatedSize();
            // Last clock is waves + 3. Cohorts written before waves are due.
            int missing = 0;
            for (int i = 0; i < keys.length; i++) {
                var value = cache.policy().getIfPresentQuietly(keys[i]);
                if (i >= calls && value == null) missing++;
                if (value != null && (i < calls || value.id != i)) throw new AssertionError("Stale or incorrect value");
            }
            if (capacity - missing > count) throw new AssertionError("Inconsistent live count");
            for (int w = 0; w < waves; w++) {
                first[w] = ticks[w * width];
                for (int worker = 1; worker < workers; worker++)
                    first[w] = Math.max(first[w], ticks[w * width + offset(worker, width, workers)]);
            }
            Arrays.sort(ticks);
            Arrays.sort(first);
            System.out.printf("%d,%.2f,%.2f,-1,-1,-1,%d,%.3f,%.3f,%.3f,%.3f,%.3f,%.3f,%d,%d,%d,%d,%.3f,-1,%d%n",
                    round, (stop - start) / (double) calls, cpu / (double) calls, count,
                    (stop - cleanup) / 1000.0, first[waves / 2] / 1000.0, percentile(ticks, .99),
                    percentile(ticks, .999), percentile(ticks, .9999), percentile(ticks, .99999),
                    over(ticks, 10), over(ticks, 50), over(ticks, 100), over(ticks, 1000),
                    ticks[ticks.length - 1] / 1000.0, missing);
        }
    }
}
