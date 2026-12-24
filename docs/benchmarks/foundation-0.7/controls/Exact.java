import com.github.benmanes.caffeine.cache.*;
import java.util.concurrent.atomic.AtomicLong;

public class Exact {
    static final int cap = 1024, n = 262144, warmups = 20, runs = 11;

    static final class Key {
        final int id;

        Key(int i) {
            id = i;
        }
    }

    public static void main(String[] args) {
        boolean listen = args[0].equals("on");
        var keys = new Key[2 * cap + n];
        for (int i = 0; i < keys.length; i++) keys[i] = new Key(i - 2 * cap);
        var callbacks = new AtomicLong();
        System.out.println("round,warm,ns,callbacks,final,evictions");

        for (int r = 0; r < warmups + runs; r++) {
            var b = Caffeine.newBuilder().maximumSize(cap).recordStats();
            if (args[1].equals("direct")) b.executor(Runnable::run);
            if (listen) b.evictionListener((Object k, Object v, RemovalCause cause) -> callbacks.incrementAndGet());
            Cache<Key, Key> c = b.build();
            for (int i = 0; i < 2 * cap; i++) c.put(keys[i], keys[i]);
            c.cleanUp();

            long baseline = c.stats().evictionCount(), before = callbacks.get();
            if (c.estimatedSize() != cap || baseline != cap
                    || before != (listen ? (long) cap * (r + 1) + (long) n * r : 0))
                throw new AssertionError("preload");

            long t = System.nanoTime();
            for (int i = 2 * cap; i < keys.length; i++) c.put(keys[i], keys[i]);
            c.cleanUp();
            long elapsed = System.nanoTime() - t;

            long calls = callbacks.get() - before, evictions = c.stats().evictionCount() - baseline;
            if (c.estimatedSize() != cap || evictions != n || calls != (listen ? n : 0))
                throw new AssertionError("count=" + c.estimatedSize() + " evictions=" + evictions + " calls=" + calls);
            System.out.println(r + "," + (r < warmups ? 1 : 0) + "," + (elapsed / (double) n)
                    + "," + calls + "," + c.estimatedSize() + "," + evictions);
        }
        java.lang.ref.Reference.reachabilityFence(keys);
    }
}
