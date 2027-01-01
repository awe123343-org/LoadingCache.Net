import com.github.benmanes.caffeine.cache.AsyncLoadingCache;
import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.LoadingCache;
import com.github.benmanes.caffeine.cache.RemovalListener;
import com.sun.management.OperatingSystemMXBean;
import com.sun.management.ThreadMXBean;
import java.lang.management.ManagementFactory;
import java.lang.ref.Reference;
import java.time.Duration;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ForkJoinPool;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;

// One caller and one backend operation at a time. Timings are per unique key,
// including any same-key joins and final cleanup, excluding backend gates.
public final class LoadPhases {
    static final class Key {
        final int id;
        Key(int id) { this.id = id; }
        public int hashCode() { return id; }
    }

    static <T> CompletableFuture<T>[] array(int n) {
        @SuppressWarnings("unchecked")
        var a = (CompletableFuture<T>[]) new CompletableFuture<?>[n];
        return a;
    }

    static void drain(AtomicInteger delivered, int target) {
        if (delivered == null) return;
        if (!ForkJoinPool.commonPool().awaitQuiescence(10, TimeUnit.SECONDS) || delivered.get() != target)
            throw new IllegalStateException("Delivered " + delivered + " of " + target + " callbacks");
    }

    public static void main(String[] args) {
        Locale.setDefault(Locale.ROOT);
        var flags = Arrays.asList(args);
        String mode = args[0];
        switch (mode) {
            case "sync", "sync-hit", "async-hit", "ready", "instant", "instantC",
                 "request", "pending", "fan", "fanC" -> {}
            default -> throw new IllegalArgumentException(mode);
        }
        int rounds = Integer.parseInt(args[1]);
        int n = Integer.parseInt(args[2]), capacity = Integer.parseInt(args[3]);
        if (n < capacity || capacity < 1 || rounds < 1) throw new IllegalArgumentException();
        int fanIn = mode.startsWith("fan") ? 8 : 1;
        var keys = new Key[n];
        CompletableFuture<Key>[] jobs = array(n);
        for (int i = 0; i < n; i++) jobs[i] = CompletableFuture.completedFuture(keys[i] = new Key(i));
        boolean hit = mode.endsWith("hit");
        boolean removal = flags.contains("removal"), eviction = flags.contains("eviction");
        if ((removal && eviction) || ((removal || eviction) && hit))
            throw new IllegalArgumentException("Select one listener on a churn workload");
        boolean sync = mode.equals("sync") || mode.equals("sync-hit");
        boolean gated = mode.equals("pending") || mode.equals("request") || mode.startsWith("fan");
        boolean detached = mode.equals("request") || mode.equals("fanC");
        boolean instant = mode.startsWith("instant");
        boolean stats = !flags.contains("nostats");
        boolean direct = flags.contains("direct");
        if (flags.contains("pool") || flags.contains("ambient")) throw new IllegalArgumentException();
        System.err.println(Runtime.version());
        System.err.printf("direct=%s, processors=%d%n", direct, Runtime.getRuntime().availableProcessors());
        var memory = ManagementFactory.getPlatformMXBean(ThreadMXBean.class);
        var os = ManagementFactory.getPlatformMXBean(OperatingSystemMXBean.class);
        if (os.getProcessCpuTime() < 0 || memory.getTotalThreadAllocatedBytes() < 0)
            throw new IllegalStateException("Process diagnostics unavailable");
        System.out.println("mode,capacity,round,unique,fan,ns,bytes,cpu,pause,collections,waiters,loads");
        for (int r = 0; r < rounds; r++) {
            CompletableFuture<Key>[] gates = gated ? array(n) : null;
            if (gated) for (int i = 0; i < n; i++) gates[i] = new CompletableFuture<>();
            var builder = Caffeine.newBuilder();
            AtomicInteger delivered = removal || eviction ? new AtomicInteger() : null;
            RemovalListener<Object, Object> receive = (key, value, cause) -> {
                if (key != value) throw new IllegalStateException("Wrong eviction payload");
                delivered.incrementAndGet();
            };
            if (removal) builder.removalListener(receive);
            if (eviction) builder.evictionListener(receive);
            if (flags.contains("weighted")) builder.maximumWeight(2L * capacity).weigher((k, v) -> 2);
            else builder.maximumSize(capacity);
            if (flags.contains("ttl")) builder.expireAfterWrite(Duration.ofHours(1));
            if (stats) builder.recordStats();
            if (direct) builder.executor(Runnable::run);
            AsyncLoadingCache<Key, Key> a = sync ? null : builder.buildAsync((key, ex) ->
                gated ? gates[key.id] : instant ? CompletableFuture.completedFuture(key) : jobs[key.id]);
            LoadingCache<Key, Key> c = sync ? builder.build(k -> k) : null;
            Cache<Key, Key> cache = sync ? c : a.synchronous();
            for (int i = 0; i < 2 * capacity; i++) {
                Key key = hit ? keys[i % capacity] : new Key(~i);
                cache.put(key, key);
            }
            if (!ForkJoinPool.commonPool().awaitQuiescence(10, TimeUnit.SECONDS)) throw new IllegalStateException();
            cache.cleanUp();
            drain(delivered, capacity);
            CompletableFuture<Key>[] waits = array(fanIn);
            System.gc();
            long allocated = memory.getTotalThreadAllocatedBytes();
            long cpu = os.getProcessCpuTime();
            long start = System.nanoTime();
            if (sync) {
                for (int i = 0; i < n; i++) {
                    var key = keys[hit ? i % capacity : i];
                    if (c.get(key) != key) throw new IllegalStateException();
                }
            } else if (!gated) {
                for (int i = 0; i < n; i++) {
                    var key = keys[hit ? i % capacity : i];
                    if (a.get(key).getNow(null) != key) throw new IllegalStateException();
                }
            } else {
                for (Key key : keys) {
                    for (int j = 0; j < fanIn; j++) {
                        var view = a.get(key);
                        if (view != gates[key.id]) throw new IllegalStateException("Wrong shared operation");
                        waits[j] = detached ? view.copy() : view;
                    }
                    gates[key.id].complete(key);
                    for (var wait : waits) if (wait.getNow(null) != key) throw new IllegalStateException();
                }
            }
            cache.cleanUp();
            drain(delivered, capacity+n);
            double ns = (System.nanoTime() - start) / (double)n;
            double processor = (os.getProcessCpuTime() - cpu) / (double)n;
            double bytes = (memory.getTotalThreadAllocatedBytes() - allocated) / (double)n;
            if (!ForkJoinPool.commonPool().awaitQuiescence(10, TimeUnit.SECONDS)) throw new IllegalStateException();
            var counters = cache.stats();
            long expected = hit ? 0 : n;
            if (cache.estimatedSize() != capacity || (stats &&
                (counters.loadSuccessCount() != expected || counters.loadFailureCount() != 0
                || counters.missCount() != expected || counters.hitCount() != (hit ? n : n * (fanIn - 1))
                || counters.evictionCount() != (hit ? 0 : n + capacity))))
                throw new IllegalStateException("Count " + cache.estimatedSize() + " " + counters);
            System.out.printf("%s,%d,%d,%d,%d,%.2f,%.2f,%.2f,,,%d,%d%n", mode,capacity,r,n,fanIn,ns,
                bytes,processor,(fanIn-1)*n,counters.loadSuccessCount());
            Reference.reachabilityFence(gates);
        }
        Reference.reachabilityFence(jobs);
    }
}
