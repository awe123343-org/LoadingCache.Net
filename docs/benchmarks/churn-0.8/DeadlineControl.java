import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import com.github.benmanes.caffeine.cache.Scheduler;
import java.time.Duration;
import java.util.Locale;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicLong;

public final class DeadlineControl {
    private static boolean shouldRetain(String mode, int count, int index) {
        return mode.equals("half") ? index % 2 == 1 : index < count;
    }

    public static void main(String[] args) {
        boolean access = switch (args[0]) {
            case "ttl" -> false;
            case "tti" -> true;
            default -> throw new IllegalArgumentException("Choose ttl or tti.");
        };
        int size = Integer.parseInt(args[1]);
        boolean shorten = args[2].equals("shorten");
        boolean prompt = shorten || args[2].equals("prompt");
        String mode = prompt ? "edit" : args[2];
        int rounds = Integer.parseInt(args[3]);
        if (size < 1 || rounds < 1) throw new IllegalArgumentException("Positive sizes required.");
        int keep = switch (mode) {
            case "half" -> size / 2;
            case "last" -> size - 1;
            case "all", "edit" -> 0;
            default -> throw new IllegalArgumentException("Choose all, half, last, edit, prompt or shorten.");
        };
        var clock = new AtomicLong();
        Object[] keys = new Object[size];
        for (int i = 0; i < size; i++) keys[i] = new Object();
        var longer = shorten ? Duration.ofDays(30) : Duration.ofSeconds(12);
        var shorter = Duration.ofSeconds(2);
        long millis = longer.toMillis();
        var builder = Caffeine.newBuilder().maximumSize(size).ticker(clock::get).recordStats();
        if (access) {
            builder.expireAfterAccess(longer);
        } else {
            builder.expireAfterWrite(longer);
        }
        if (prompt) builder.scheduler(Scheduler.systemScheduler());
        Cache<Object, Object> cache = builder.build();
        var policy = (access ? cache.policy().expireAfterAccess() : cache.policy().expireAfterWrite())
                .orElseThrow();
        System.err.println(Runtime.version());
        System.out.println("round,edits,nsPerEdit,bytesPerEdit,firstNs,remaining,passes,drainNs,evictions,prepNs,totalNs");
        for (int round = 0; round < rounds; round++) {
            if (round == 0 || !mode.equals("edit")) {
                policy.setExpiresAfter(longer);
                for (Object key : keys) {
                    clock.addAndGet(1_000L);
                    cache.put(key, key);
                }
                cache.cleanUp();
                if (cache.estimatedSize() != size) {
                    throw new IllegalStateException("Incorrect population.");
                }
            }

            if (mode.equals("edit")) {
                int edits = 0;
                long start = System.nanoTime();
                long elapsed;
                do {
                    if (shorten) {
                        for (int i = 0; i < 64; i++) {
                            policy.setExpiresAfter(--millis, TimeUnit.MILLISECONDS);
                        }
                    } else {
                        for (int i = 0; i < 32; i++) {
                            policy.setExpiresAfter(shorter);
                            policy.setExpiresAfter(longer);
                        }
                    }
                    edits += 64;
                    elapsed = System.nanoTime() - start;
                } while (elapsed < 60_000_000L);
                if (cache.estimatedSize() != size || !policy.getExpiresAfter().equals(Duration.ofMillis(millis))
                        || cache.stats().evictionCount() != 0) {
                    throw new IllegalStateException("Edit changed the population.");
                }
                System.out.printf(Locale.ROOT, "%d,%d,%.3f,,0,%d,0,0,0,,%n",
                        round, edits, (double) elapsed / edits, size);
                continue;
            }

            clock.addAndGet(Duration.ofSeconds(4).toNanos());
            long renewed = System.nanoTime();
            if (keep != 0) {
                for (int i = 0; i < size; i++) {
                    if (!shouldRetain(mode, keep, i)) continue;
                    if (access) {
                        if (cache.getIfPresent(keys[i]) != keys[i]) {
                            throw new IllegalStateException("Unexpected miss.");
                        }
                    } else {
                        cache.put(keys[i], keys[i]);
                    }
                }
                cache.cleanUp();
            }

            long prior = cache.stats().evictionCount();
            long before = System.nanoTime();
            policy.setExpiresAfter(shorter);
            long set = System.nanoTime();
            cache.cleanUp();
            long first = System.nanoTime();
            long remaining = cache.estimatedSize();
            int passes = 1;
            while (cache.estimatedSize() > keep && passes <= size + 10) {
                cache.cleanUp();
                passes++;
            }
            long drained = System.nanoTime();
            long expired = cache.stats().evictionCount() - prior;
            if (cache.estimatedSize() != keep || expired != size - keep) {
                int visible = 0;
                for (int i = 0; i < size; i++) {
                    Object value = cache.policy().getIfPresentQuietly(keys[i]);
                    Object expected = shouldRetain(mode, keep, i) ? keys[i] : null;
                    if (value != expected) throw new IllegalStateException("Incorrect visibility.");
                    if (value != null) visible++;
                }
                System.err.printf(Locale.ROOT, "visible=%d residents=%d removed=%d passes=%d%n",
                        visible, cache.estimatedSize(), expired, passes);
                throw new IllegalStateException("Unexpected result " + cache.estimatedSize()
                        + ", " + expired + ", " + passes + ".");
            }
            policy.setExpiresAfter(longer);
            for (int i = 0; i < size; i++) {
                Object expected = shouldRetain(mode, keep, i) ? keys[i] : null;
                if (cache.policy().getIfPresentQuietly(keys[i]) != expected) {
                    throw new IllegalStateException("Expired or missed the wrong identity.");
                }
            }
            System.out.printf(Locale.ROOT, "%d,1,%d,,%d,%d,%d,%d,%d,%d,%d%n",
                    round, set - before, first - set, remaining, passes, drained - set, expired,
                    before - renewed, drained - renewed);
            cache.invalidateAll();
        }
    }
}
