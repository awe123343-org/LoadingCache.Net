import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import java.time.Duration;

public class Timed {
    static final int CAPACITY = 1024;
    static final int CHANGES = 263168;

    record Key(int id) {}

    public static void main(String[] args) {
        int warmup = Integer.parseInt(args[1]);
        int runs = Integer.parseInt(args[2]);
        var keys = new Key[CAPACITY * 2];
        for (int i = 0; i < keys.length; ++i) keys[i] = new Key(i);

        System.out.println("sample,warmup,ns,bytes,count");
        for (int sample = 0; sample < warmup + runs; ++sample) {
            var builder = Caffeine.newBuilder().maximumSize(CAPACITY).recordStats();
            if (args[0].equals("ttl")) builder.expireAfterWrite(Duration.ofHours(1));
            else if (args[0].equals("tti")) builder.expireAfterAccess(Duration.ofHours(1));
            else throw new IllegalArgumentException("Use ttl or tti.");
            Cache<Key, Key> cache = builder.build();
            for (int i = 0; i < CAPACITY; ++i) cache.put(keys[i], keys[i]);
            cache.cleanUp();

            long start = System.nanoTime();
            for (int update = 0; update < CHANGES; ++update)
                cache.put(keys[update & (CAPACITY - 1)], keys[(update + CAPACITY) & (CAPACITY * 2 - 1)]);
            cache.cleanUp();
            long ns = System.nanoTime() - start;

            if (cache.estimatedSize() != CAPACITY || cache.stats().evictionCount() != 0)
                throw new AssertionError("Incorrect replacement accounting.");
            for (int i = 0; i < CAPACITY; ++i)
                if (cache.getIfPresent(keys[i]) != keys[CAPACITY + i]) throw new AssertionError("Incorrect final version.");
            System.out.println(sample + "," + (sample < warmup ? 1 : 0) + "," + ns / (double)CHANGES + ",," + cache.estimatedSize());
        }
    }
}
