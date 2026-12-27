import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import java.time.Duration;
import java.util.Locale;
import java.util.concurrent.atomic.AtomicLong;

public final class DurationControl {
    public static void main(String[] args) {
        boolean access = switch (args[0]) {
            case "ttl" -> false;
            case "tti" -> true;
            default -> throw new IllegalArgumentException("Choose ttl or tti.");
        };
        int residents = Integer.parseInt(args[1]);
        var shorter = Duration.ofMinutes(1);
        var longer = Duration.ofMinutes(2);
        var clock = new AtomicLong();
        var builder = Caffeine.newBuilder().maximumSize(65_536).ticker(clock::get).recordStats();
        if (access) {
            builder.expireAfterAccess(longer);
        } else {
            builder.expireAfterWrite(longer);
        }
        Cache<Object, Object> cache = builder.build();
        var policy = (access ? cache.policy().expireAfterAccess() : cache.policy().expireAfterWrite())
                .orElseThrow();
        Object[] keys = new Object[residents];
        for (int i = 0; i < residents; i++) {
            Object key = keys[i] = new Object();
            cache.put(key, key);
        }
        cache.cleanUp();

        System.out.println("round,warmup,change,calls,ns,bytes");
        for (int round = 0; round < 17; round++) {
            for (int phase = 0; phase < 2; phase++) {
                boolean change = (round + phase) % 2 == 0;
                int calls = 0;
                long start = System.nanoTime();
                long elapsed;
                do {
                    if (change) policy.setExpiresAfter(shorter);
                    cache.cleanUp();
                    if (change) policy.setExpiresAfter(longer);
                    cache.cleanUp();
                    calls += 2;
                    elapsed = System.nanoTime() - start;
                } while (elapsed < 100_000_000L);
                if (cache.estimatedSize() != residents || !policy.getExpiresAfter().equals(longer)
                        || cache.stats().evictionCount() != 0) {
                    throw new IllegalStateException("Unexpected state after duration changes.");
                }
                System.out.printf(Locale.ROOT, "%d,%b,%b,%d,%.5f,%n",
                        round, round < 8, change, calls, (double) elapsed / calls);
            }
        }

        clock.set(Duration.ofSeconds(90).toNanos());
        cache.cleanUp();
        for (Object key : keys) {
            if (cache.policy().getIfPresentQuietly(key) != key) {
                throw new IllegalStateException("Expired before the new deadline.");
            }
        }
        policy.setExpiresAfter(shorter);
        cache.cleanUp();
        for (Object key : keys) {
            if (cache.getIfPresent(key) != null) {
                throw new IllegalStateException("Visible past the shortened deadline.");
            }
        }
        // Physical expiration can span several maintenance passes.
        long remaining;
        int passes = 0;
        do {
            cache.cleanUp();
            remaining = cache.estimatedSize();
            passes++;
        } while (remaining != 0 && passes < residents);
        System.err.println("Final maintenance passes " + passes);
        if (remaining != 0 || cache.stats().evictionCount() != residents) {
            throw new IllegalStateException("Expiration count mismatch.");
        }
    }
}
