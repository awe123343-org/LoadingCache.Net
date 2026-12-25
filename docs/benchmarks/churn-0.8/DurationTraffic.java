import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.Scheduler;
import java.time.Duration;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.locks.LockSupport;

public final class DurationTraffic {
    private static final int SIZE = 65_536;
    private static final int BATCH = 64;
    private static final int EDITS = 40;
    private static final long SECOND = 1_000_000_000L;

    public static void main(String[] args) throws InterruptedException {
        System.err.println(Runtime.version());
        if (args.length != 1 && !(args.length == 2 && args[1].equals("prompt"))) {
            throw new IllegalArgumentException("Usage: writers [prompt]");
        }
        int workers = Integer.parseInt(args[0]);
        if (workers < 1 || workers > SIZE / BATCH) throw new IllegalArgumentException();
        var longer = Duration.ofMinutes(2);
        var shorter = Duration.ofMinutes(1);
        var builder = Caffeine.newBuilder()
                .maximumSize(SIZE).recordStats()
                .expireAfterWrite(longer).expireAfterAccess(longer);
        if (args.length == 2) builder.scheduler(Scheduler.systemScheduler());
        Cache<Object, Object> cache = builder.build();
        var write = cache.policy().expireAfterWrite().orElseThrow();
        var access = cache.policy().expireAfterAccess().orElseThrow();
        Object[] keys = new Object[SIZE];
        Object[] values = new Object[SIZE];
        for (int i = 0; i < SIZE; i++) {
            keys[i] = new Object();
            values[i] = new Object();
            cache.put(keys[i], keys[i]);
        }
        cache.cleanUp();
        System.out.println("pair,edit,writers,puts,workerNs,slowBatches,maxBatchNs,edits,p50SetNs,p95SetNs,lateStarts");
        long[] totals = new long[workers];
        for (int pair = 0; pair < 5; pair++) {
            for (int arm = 0; arm < 2; arm++) {
                boolean edit = (pair + arm) % 2 == 0;
                long[] start = new long[1];
                var ready = new CountDownLatch(workers);
                var go = new CountDownLatch(1);
                Thread[] threads = new Thread[workers];
                long[] puts = new long[workers];
                long[] end = new long[workers];
                long[] slowBatches = new long[workers];
                long[] max = new long[workers];
                for (int w = 0; w < workers; w++) {
                    int id = w;
                    threads[w] = new Thread(() -> {
                        int offset = id * BATCH;
                        long count = 0, slow = 0, longest = 0;
                        ready.countDown();
                        try {
                            go.await();
                        } catch (InterruptedException e) {
                            throw new IllegalStateException(e);
                        }
                        long last = System.nanoTime();
                        do {
                            Object[] source = ((totals[id] + count) & 1) == 0 ? values : keys;
                            for (int i = offset; i < offset + BATCH; i++) {
                                cache.put(keys[i], source[i]);
                            }
                            long current = System.nanoTime();
                            longest = Math.max(longest, current - last);
                            if (current - last >= SECOND / 1000) slow++;
                            last = current;
                            count++;
                        } while (last - start[0] < SECOND);
                        totals[id] += count;
                        puts[id] = count * BATCH;
                        end[id] = last;
                        slowBatches[id] = slow;
                        max[id] = longest;
                    });
                    threads[w].start();
                }
                long[] elapsed = new long[EDITS];
                int late = 0;
                ready.await();
                start[0] = System.nanoTime();
                go.countDown();
                for (int i = 0; i < EDITS; i++) {
                    long due = start[0] + (2 * i + 1) * SECOND / (2 * EDITS);
                    long wait;
                    while ((wait = due - System.nanoTime()) > 0) LockSupport.parkNanos(wait);
                    long before = System.nanoTime();
                    if (before - start[0] >= SECOND) late++;
                    if (edit) {
                        ((i & 1) == 0 ? write : access).setExpiresAfter((i & 2) == 0 ? shorter : longer);
                    }
                    elapsed[i] = System.nanoTime() - before;
                }
                for (Thread thread : threads) thread.join();
                cache.cleanUp();
                if (cache.estimatedSize() != SIZE || !write.getExpiresAfter().equals(longer)
                        || !access.getExpiresAfter().equals(longer)
                        || Arrays.stream(puts).min().orElseThrow() == 0) {
                    throw new IllegalStateException("Incorrect final state.");
                }
                for (int i = 0; i < SIZE; i++) {
                    var expected = i / BATCH < workers && (totals[i / BATCH] & 1) == 1 ? values[i] : keys[i];
                    if (cache.policy().getIfPresentQuietly(keys[i]) != expected)
                        throw new IllegalStateException("Lost a write.");
                }
                Arrays.sort(elapsed);
                System.out.printf(Locale.ROOT, "%d,%d,%d,%d,%d,%d,%d,%d,%d,%d,%d%n",
                        pair, edit ? 1 : 0, workers, Arrays.stream(puts).sum(),
                        Arrays.stream(end).max().orElseThrow() - start[0], Arrays.stream(slowBatches).sum(),
                        Arrays.stream(max).max().orElseThrow(), edit ? EDITS : 0, edit ? elapsed[19] : 0,
                        edit ? elapsed[37] : 0, late);
            }
        }
    }
}
