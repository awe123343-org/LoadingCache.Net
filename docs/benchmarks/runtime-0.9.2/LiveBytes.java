import com.github.benmanes.caffeine.cache.AsyncLoadingCache;
import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.Expiry;
import com.sun.management.HotSpotDiagnosticMXBean;
import com.sun.management.ThreadMXBean;
import java.lang.management.ManagementFactory;
import java.lang.management.MemoryMXBean;
import java.lang.ref.Reference;
import java.time.Duration;
import java.util.Arrays;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ForkJoinPool;
import java.util.concurrent.TimeUnit;

public final class LiveBytes {
    static final ThreadMXBean THREADS = ManagementFactory.getPlatformMXBean(ThreadMXBean.class);
    static final MemoryMXBean MEM = ManagementFactory.getMemoryMXBean();
    static final class Key {
        final int id;
        Key(int i) { id = i; }
        public int hashCode() { return id; }
    }
    record Rule(long time) implements Expiry<Key, Key> {
        public long expireAfterCreate(Key k, Key v, long n) { return time; }
        public long expireAfterUpdate(Key k, Key v, long n, long d) { return d; }
        public long expireAfterRead(Key k, Key v, long n, long d) { return d; }
    }
    record Bytes(long allocated, long live, long clear, long fill, long ready) {}
    static final Duration HOUR = Duration.ofHours(1);
    static long allocated() { return THREADS.getTotalThreadAllocatedBytes(); }
    static long live() {
        System.gc();
        System.gc();
        return MEM.getHeapMemoryUsage().getUsed();
    }
    static Key[] keys(int n) {
        Key[] keys = new Key[n];
        for (int i = 0; i < n; i++) keys[i] = new Key(i);
        return keys;
    }
    static <T> CompletableFuture<T>[] array(int n) {
        @SuppressWarnings("unchecked")
        var a = (CompletableFuture<T>[]) new CompletableFuture<?>[n];
        return a;
    }
    static void calibrate(int n) {
        long before = live();
        long a = allocated();
        var keys = keys(n);
        long made = allocated() - a;
        long kept = live() - before;
        Reference.reachabilityFence(keys);
        System.err.printf("Control allocated %d, retained %d.%n", made, kept);
        if (Math.abs(made - kept) > made / 100.0) throw new IllegalStateException("Failed heap calibration");
    }
    static void clean(Cache<Key, Key> cache) {
        if (!ForkJoinPool.commonPool().awaitQuiescence(10, TimeUnit.SECONDS))
            throw new IllegalStateException("Stalled common pool");
        cache.cleanUp();
    }
    static Caffeine<Object, Object> settings(String kind, int n) {
        var builder = Caffeine.newBuilder().recordStats();
        if (kind.startsWith("weight")) builder.maximumWeight(2L*n).weigher((key,value)->2);
        else builder.maximumSize(n);
        switch (kind) {
            case "ttl", "weight-ttl" -> builder.expireAfterWrite(HOUR);
            case "tti" -> builder.expireAfterAccess(HOUR);
            case "both" -> builder.expireAfterWrite(HOUR).expireAfterAccess(HOUR);
            case "var", "weight-var" -> builder.expireAfter(new Rule(HOUR.toNanos()));
            case "infinite" -> builder.expireAfter(new Rule(Long.MAX_VALUE));
            case "completed-eviction" -> builder.evictionListener((k,v,c) -> {});
            case "completed-removal" -> builder.removalListener((k,v,c) -> {});
            case "plain", "empty", "weight", "task", "completed", "pending", "wait", "wait8" -> {}
            default -> throw new IllegalArgumentException(kind);
        }
        return builder;
    }
    static void reduce(Key[] keys, Key[] scan, String mode, int round) {
        int n = keys.length;
        int remaining = n / 32;
        boolean sparse = mode.startsWith("sparse-");
        String kind = sparse ? mode.substring(7) : mode;
        if (remaining == 0) throw new IllegalArgumentException(mode);
        long baseline = live();
        Cache<Key, Key> cache = settings(kind, n).build();
        for (Key key : keys) cache.put(key, key);
        clean(cache);
        long full = live() - baseline;
        for (Key key : scan) cache.put(key, key);
        clean(cache);
        if (cache.estimatedSize() != n) throw new IllegalStateException();
        long high = live() - baseline;
        if (sparse) {
            int remove = n - remaining;
            outer: for (Key[] block : new Key[][]{keys, scan})
                for (Key key : block)
                    if (cache.asMap().remove(key) != null && --remove == 0) break outer;
            clean(cache);
            if (cache.estimatedSize() != remaining) throw new IllegalStateException();
        }
        long before = sparse ? live() - baseline : high;
        long maximum = kind.equals("weight-ttl") ? 2L * remaining : remaining;
        var eviction = cache.policy().eviction().orElseThrow();
        long bytes = allocated();
        long start = System.nanoTime();
        eviction.setMaximum(maximum);
        cache.cleanUp();
        long ns = System.nanoTime() - start;
        bytes = allocated() - bytes;
        clean(cache);
        if (cache.estimatedSize() != remaining || eviction.weightedSize().orElse(remaining) != maximum)
            throw new IllegalStateException();
        long after = live() - baseline;
        for (Key key : keys) cache.invalidate(key);
        for (Key key : scan) cache.invalidate(key);
        clean(cache);
        if (cache.estimatedSize() != 0) throw new IllegalStateException();
        long empty = live() - baseline;
        cache.invalidateAll();
        clean(cache);
        long clear = live() - baseline;
        Reference.reachabilityFence(cache);
        System.out.printf("%s,%d,%d,%d,%d,%d,%d,%d,%d,%d,%d,%d%n", mode, n, round,
                remaining, full, high, before, after, empty, clear, bytes, ns);
    }
    static Bytes fill(Key[] keys, CompletableFuture<Key>[] waits, CompletableFuture<Key>[] gates, String mode) {
        int n = keys.length;
        if (mode.equals("instances") || mode.equals("stats-instances")) {
            Cache<?, ?>[] caches = new Cache<?, ?>[256];
            long baseline = live();
            long initial = allocated();
            for (int i = 0; i < caches.length; i++) {
                var settings = Caffeine.newBuilder().maximumSize(n);
                if (mode.equals("stats-instances")) settings.recordStats();
                caches[i] = settings.build();
            }
            long allocation = (allocated() - initial) / caches.length;
            long kept = (live() - baseline) / caches.length;
            for (var instance : caches) {
                instance.invalidateAll();
                instance.cleanUp();
            }
            ForkJoinPool.commonPool().awaitQuiescence(1, TimeUnit.MINUTES);
            long afterClear = (live() - baseline) / caches.length;
            Reference.reachabilityFence(caches);
            return new Bytes(allocation, kept, afterClear, 0, kept);
        }
        boolean sync = mode.startsWith("sync-");
        String kind = sync ? mode.substring(5) : mode;
        CompletableFuture<Key>[] requests = array(kind.equals("wait8") ? n * 7 : 0);
        long before = live();
        long a = allocated();
        var builder = settings(kind, n);
        AsyncLoadingCache<Key, Key> async = sync ? null : builder.buildAsync((k, ex) ->
            gates == null ? CompletableFuture.completedFuture(k) : gates[k.id]);
        Cache<Key, Key> cache = sync ? builder.build() : async.synchronous();
        long start = allocated();
        if (!kind.equals("empty")) for (Key key : keys) {
            if (gates != null) {
                var shared = async.get(key);
                waits[key.id] = kind.equals("wait") ? shared.copy() : shared;
                if (kind.equals("wait8")) for (int j = 0; j < 7; j++)
                    requests[7 * key.id + j] = async.get(key).copy();
            } else if (kind.equals("completed") || kind.equals("completed-eviction") || kind.equals("completed-removal")) {
                if (async.get(key).getNow(null) != key) throw new IllegalStateException();
            } else {
                cache.put(key, key);
                if (kind.equals("task") && async.getIfPresent(key).getNow(null) != key)
                    throw new IllegalStateException();
            }
        }
        clean(cache);
        long total = allocated();
        long retained = live() - before;
        long ready = retained;
        if (gates != null) {
            for (Key key : keys) gates[key.id].complete(key);
            for (Key key : keys) if (waits[key.id].join() != key) throw new IllegalStateException();
            for (int i = 0; i < requests.length; i++) if (requests[i].join() != keys[i / 7])
                throw new IllegalStateException();
            Arrays.fill(waits, null);
            Arrays.fill(requests, null);
            clean(cache);
            ready = live() - before;
        }
        if (cache.estimatedSize() != (kind.equals("empty") ? 0 : n))
            throw new IllegalStateException("wrong occupancy " + cache.estimatedSize());
        cache.invalidateAll();
        clean(cache);
        long clear = live() - before;
        if (cache.estimatedSize() != 0) throw new IllegalStateException();
        Reference.reachabilityFence(requests);
        Reference.reachabilityFence(cache);
        Reference.reachabilityFence(async);
        Reference.reachabilityFence(gates);
        return new Bytes(total - a, retained, clear, total - start, ready);
    }
    public static void main(String[] args) {
        int n = Integer.parseInt(args[0]), rounds = Integer.parseInt(args[1]);
        System.err.println(Runtime.version());
        var hs = ManagementFactory.getPlatformMXBean(HotSpotDiagnosticMXBean.class);
        System.err.println(hs.getVMOption("UseCompressedOops"));
        System.err.println(hs.getVMOption("UseG1GC"));
        if (!THREADS.isThreadAllocatedMemoryEnabled() || allocated() < 0) throw new IllegalStateException();
        Reference.reachabilityFence(keys(8192));
        live();
        calibrate(Math.max(n, 262144));
        var keys = keys(n);
        if (args[2].equals("reduce")) {
            System.out.println("case,count,round,remaining,full,high,before,after,empty,clear,allocated,reduceNs");
            Key[] scan = new Key[n];
            for (int i = 0; i < n; i++) scan[i] = new Key(n + i);
            for (int i = 3; i < args.length; i++)
                for (int j = 0; j < rounds; j++) reduce(keys, scan, args[i], j);
            Reference.reachabilityFence(scan);
            Reference.reachabilityFence(keys);
            return;
        }
        CompletableFuture<Key>[] waits = array(n);
        System.out.println("case,count,round,allocated,live,clear,disposed,loadAlloc,readyLive");
        for (int i = 2; i < args.length; i++) {
            String kind = args[i];
            for (int j = 0; j < rounds; j++) {
                CompletableFuture<Key>[] gates = null;
                if (kind.equals("pending") || kind.equals("wait") || kind.equals("wait8")) {
                    gates = array(n);
                    for (int k = 0; k < n; k++) gates[k] = new CompletableFuture<>();
                }
                var result = fill(keys, waits, gates, kind);
                System.out.printf("%s,%d,%d,%d,%d,%d,,%d,%d%n", kind, n, j, result.allocated(), result.live(),
                    result.clear(), result.fill(), result.ready());
                Reference.reachabilityFence(gates);
                Reference.reachabilityFence(waits);
                Reference.reachabilityFence(keys);
            }
        }
    }
}
