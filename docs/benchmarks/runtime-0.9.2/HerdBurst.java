import com.github.benmanes.caffeine.cache.AsyncLoadingCache;
import com.github.benmanes.caffeine.cache.Caffeine;
import com.sun.management.OperatingSystemMXBean;
import com.sun.management.ThreadMXBean;
import java.lang.management.ManagementFactory;
import java.time.Duration;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.ForkJoinPool;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;

// Only the shared-future rows are paired. A worker cancellation token has
// no direct equivalent in the Caffeine API.
public final class HerdBurst {
    record Key(int id) {
        @Override public int hashCode() { return id; }
    }

    static double micros(long[] sorted, double q) {
        return sorted[(int)Math.floor((sorted.length - 1) * q)] / 1e3;
    }

    public static void main(String[] args) throws InterruptedException {
        Locale.setDefault(Locale.ROOT);
        int n = Integer.parseInt(args[0]), rounds = Integer.parseInt(args[1]);
        int workers = Integer.parseInt(args[2]), span = Integer.parseInt(args[3]);
        if (!args[4].equals("free") || workers <= 0 || rounds <= 0 ||
            span < 1 || n < span || Integer.bitCount(span) != 1)
            throw new IllegalArgumentException();
        boolean ttl = switch (args[5]) {
            case "ttl" -> true;
            case "no" -> false;
            default -> throw new IllegalArgumentException();
        };
        var keys = new Key[span];
        Arrays.setAll(keys, Key::new);
        var os = ManagementFactory.getPlatformMXBean(OperatingSystemMXBean.class);
        var memory = ManagementFactory.getPlatformMXBean(ThreadMXBean.class);
        if (os.getProcessCpuTime() < 0 || memory.getTotalThreadAllocatedBytes() < 0)
            throw new IllegalStateException("Process counters unavailable");
        System.err.println(Runtime.version());
        System.out.println("workers,span,n,round,token,ttl,ns,bytes,cpu,p99,p999,p9999,max,finish,contended,loads,joins");
        for (int r = 0; r < rounds; r++) {
            var gates = new java.util.ArrayList<CompletableFuture<Key>>(span);
            for (int i = 0; i < span; i++) gates.add(new CompletableFuture<>());
            var builder = Caffeine.newBuilder().maximumSize(Math.max(4096, span)).recordStats();
            if (ttl) builder.expireAfterWrite(Duration.ofHours(2));
            var calls = new AtomicInteger();
            AsyncLoadingCache<Key, Key> cache = builder.buildAsync((key, executor) -> {
                calls.incrementAndGet();
                return gates.get(key.id());
            });
            var owners = Arrays.stream(keys).map(cache::get).toList();
            if (calls.get() != span || owners.stream().anyMatch(CompletableFuture::isDone))
                throw new IllegalStateException();

            var views = new CompletableFuture<?>[Math.multiplyExact(n, workers)];
            long[] latency = new long[views.length];
            var ready = new CountDownLatch(workers);
            var go = new CountDownLatch(1);
            var threads = new Thread[workers];
            for (int w = 0; w < workers; w++) {
                int offset = w * n;
                threads[w] = new Thread(() -> {
                    ready.countDown();
                    try { go.await(); }
                    catch (InterruptedException e) { throw new IllegalStateException(e); }
                    for (int i = 0; i < n; i++) {
                        Key key = keys[i & (span - 1)];
                        long begin = System.nanoTime();
                        var waiter = cache.get(key);
                        latency[offset + i] = System.nanoTime() - begin;
                        views[offset + i] = waiter;
                    }
                });
                threads[w].start();
            }
            ready.await();
            long bytes = memory.getTotalThreadAllocatedBytes();
            long cpu = os.getProcessCpuTime();
            long begin = System.nanoTime();
            go.countDown();
            for (var t : threads) t.join();
            long elapsed = System.nanoTime() - begin;
            cpu = os.getProcessCpuTime() - cpu;
            bytes = memory.getTotalThreadAllocatedBytes() - bytes;

            for (var v : views) if (v.isDone()) throw new IllegalStateException();
            long close = System.nanoTime();
            for (var key : keys) gates.get(key.id()).complete(key);
            for (var owner : owners) owner.join();
            for (var v : views) v.join();
            long end = System.nanoTime();
            for (int w = 0; w < workers; w++)
                for (int i = 0; i < n; i++)
                    if (views[w * n + i].join() != keys[i & (span - 1)]) throw new IllegalStateException();
            for (var key : keys) if (owners.get(key.id()).join() != key) throw new IllegalStateException();
            if (!ForkJoinPool.commonPool().awaitQuiescence(10, TimeUnit.SECONDS)) throw new IllegalStateException();
            var settled = cache.synchronous();
            settled.cleanUp();
            if (calls.get() != span || settled.estimatedSize() != span ||
                settled.stats().loadSuccessCount() != span || settled.stats().requestCount() != span + (long)views.length)
                throw new IllegalStateException(settled.stats().toString());
            Arrays.sort(latency);
            double count = views.length;
            System.out.printf("%d,%d,%d,%d,false,%b,%.3f,%.2f,%.2f,%.3f,%.3f,%.3f,%.3f,%.3f,,%d,%d%n",
                workers, span, n, r, ttl, elapsed / count, bytes / count, cpu / count,
                micros(latency, .99), micros(latency, .999), micros(latency, .9999), micros(latency, 1),
                (end - close) / 1e6, calls.get(), views.length);
        }
    }
}
