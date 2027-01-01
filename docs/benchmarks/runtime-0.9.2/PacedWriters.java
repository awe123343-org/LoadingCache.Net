import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.LoadingCache;
import java.io.BufferedOutputStream;
import java.io.DataOutputStream;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;
import java.time.Duration;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.Semaphore;
import java.util.concurrent.atomic.AtomicReference;

// One scheduler publishes fixed-size bursts to independent FIFO lanes.
// Include dispatch delay and earlier work on that lane in every response.
public final class PacedWriters {
    static final int WORKERS = 10;
    static final int WIDTH = 64;
    static final int ROUNDS = 12;
    static final int WARMUPS = 4;
    static final int CAPACITY = 65_536;
    static final int PER_WORKER = 32_768;
    static final class Key {}

    // One window can contain the entire tail of four pooled processes.
    static int keep(int n) {
        return (n * (ROUNDS - WARMUPS) * 4 + 999) / 1000 + 1;
    }

    public static void main(String[] args) throws Exception {
        Locale.setDefault(Locale.ROOT);
        if (args.length < 2 || args.length > 3 || !java.util.Set.of("load", "put", "idle").contains(args[1]))
            throw new IllegalArgumentException("Supply requests per second, load, put or idle, and an optional tail file.");
        int rate = Integer.parseInt(args[0]);
        if (rate < 1) throw new IllegalArgumentException("Expected a positive rate.");
        String mode = args[1];
        int length = PER_WORKER * WORKERS;
        long[] calls = new long[length], queued = new long[length], total = new long[length];
        long[] offsets = new long[length / WIDTH];
        int perRound = keep(offsets.length) + 3 * keep(length);
        long[] tails = args.length == 3 ? new long[(ROUNDS - WARMUPS) * perRound] : null;
        for (int j = 0; j < offsets.length; j++)
            offsets[j] = (long) j * WIDTH * 1_000_000_000L / rate;

        LoadingCache<Key, Key> cache = Caffeine.newBuilder().recordStats()
            .maximumWeight(2L * CAPACITY).weigher((key, value) -> 2)
            .expireAfterWrite(Duration.ofMinutes(20)).build(key -> key);
        for (int i = 0; i < 2 * CAPACITY; ++i) {
            var key = new Key();
            cache.put(key, key);
        }
        cache.cleanUp();
        var eviction = cache.policy().eviction().orElseThrow();
        System.err.println(Runtime.version());
        System.out.println("round,mode,rate,part,elapsedMs,medUs,p99us,p999us,p9999us,maxUs,over1ms,over10ms,meanUs");
        for (int round = 0; round < ROUNDS; ++round) {
            CountDownLatch ready = new CountDownLatch(WORKERS), start = new CountDownLatch(1);
            AtomicReference<Throwable> error = new AtomicReference<>();
            Semaphore[] lanes = new Semaphore[WORKERS];
            Thread[] threads = new Thread[WORKERS];
            long[] dispatch = new long[length / WIDTH];
            long[] epoch = new long[1];
            for (int w = 0; w < WORKERS; w++) {
                int lane = w;
                lanes[lane] = new Semaphore(0);
                threads[lane] = new Thread(() -> {
                    try {
                        ready.countDown();
                        start.await();
                        for (int j = lane; j < offsets.length; j += WORKERS) {
                            lanes[lane].acquire();
                            long target = epoch[0] + offsets[j];
                            int first = lane * PER_WORKER + j / WORKERS * WIDTH;
                            for (int i = first; i < first + WIDTH; i++) {
                                var key = new Key();
                                long t0 = System.nanoTime();
                                if (mode.equals("load")) {
                                    if (cache.get(key) != key) throw new IllegalStateException("Wrong value");
                                } else if (mode.equals("put")) cache.put(key, key);
                                else java.lang.ref.Reference.reachabilityFence(key);
                                long t1 = System.nanoTime();
                                calls[i] = t1 - t0;
                                queued[i] = t0 - target;
                                total[i] = t1 - target;
                            }
                        }
                    } catch (Throwable t) {
                        error.compareAndSet(null, t);
                    }
                });
                threads[lane].start();
            }
            ready.await();
            var before = cache.stats();
            epoch[0] = System.nanoTime() + 2_000_000L;
            start.countDown();
            for (int j = 0; j < dispatch.length; ++j) {
                long target = epoch[0] + offsets[j];
                long clock;
                while ((clock = System.nanoTime()) < target) Thread.onSpinWait();
                dispatch[j] = clock - target;
                lanes[j % WORKERS].release();
            }
            for (Thread t : threads) t.join();
            double elapsed = (System.nanoTime() - epoch[0]) / 1e6;
            if (error.get() != null) throw new IllegalStateException(error.get());
            cache.cleanUp();
            var delta = cache.stats().minus(before);
            int loads = mode.equals("load") ? length : 0;
            if (cache.estimatedSize() != CAPACITY || eviction.weightedSize().orElseThrow() != 2L * CAPACITY
                    || delta.missCount() != loads || delta.hitCount() != 0
                    || delta.loadSuccessCount() != loads || delta.loadFailureCount() != 0
                    || delta.evictionCount() != (mode.equals("idle") ? 0 : length)
                    || Arrays.stream(queued).min().orElseThrow() < 0 || Arrays.stream(calls).min().orElseThrow() < 0
                    || Arrays.stream(calls).sum() + Arrays.stream(queued).sum() != Arrays.stream(total).sum())
                throw new IllegalStateException("Invalid sample at " + round + " " + delta);
            report(round, mode, rate, "dispatch", elapsed, dispatch);
            report(round, mode, rate, "call", elapsed, calls);
            report(round, mode, rate, "queue", elapsed, queued);
            report(round, mode, rate, "total", elapsed, total);
            if (tails != null && round >= WARMUPS) {
                // report has already sorted all four arrays.
                int pos = (round - WARMUPS) * perRound;
                pos = save(tails, pos, dispatch);
                pos = save(tails, pos, calls);
                pos = save(tails, pos, queued);
                pos = save(tails, pos, total);
                if (pos != (round - WARMUPS + 1) * perRound)
                    throw new IllegalStateException("Incomplete tail.");
            }
        }
        if (tails != null) {
            try (var out = new DataOutputStream(new BufferedOutputStream(
                    Files.newOutputStream(Path.of(args[2]), StandardOpenOption.CREATE_NEW)))) {
                out.writeLong(Long.reverseBytes(1_000_000_000L));
                for (long tick : tails) out.writeLong(Long.reverseBytes(tick));
            }
        }
    }

    static int save(long[] tails, int offset, long[] data) {
        int count = keep(data.length);
        System.arraycopy(data, data.length - count, tails, offset, count);
        return offset + count;
    }

    static void report(int round, String mode, int rate, String part, double elapsed, long[] data) {
        Arrays.sort(data);
        int n = data.length;
        System.out.printf("%d,%s,%d,%s,%.3f,%.3f,%.3f,%.3f,%.3f,%.3f,%d,%d,%.3f%n", round, mode, rate, part,
            elapsed, data[(int) ((n - 1) * .5)] / 1e3, data[(int) ((n - 1) * .99)] / 1e3,
            data[(int) ((n - 1) * .999)] / 1e3, data[(int) ((n - 1) * .9999)] / 1e3, data[n - 1] / 1e3,
            Arrays.stream(data).filter(t -> t > 1_000_000L).count(),
            Arrays.stream(data).filter(t -> t > 10_000_000L).count(), Arrays.stream(data).sum() / (1e3 * n));
    }
}
