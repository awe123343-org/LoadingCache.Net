import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import java.nio.file.Files;
import java.nio.file.Path;
import java.time.Duration;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.concurrent.CyclicBarrier;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicLong;

public final class WeightedReplay {
    private static final int SIZE = 65_536;
    private static final int BUDGET = 2 * SIZE;
    private static final int BLOCKS = 16;

    private record Result(long hits, long sum) {}

    private record Key(int id, int written) {
        @Override public int hashCode() { return id; }

        int weight() {
            int bucket = (id * 0x9e3779b9) >>> 28;
            return bucket == 0 ? 0 : bucket <= 12 ? 1 : bucket <= 14 ? 4 : 12;
        }

        void check(Key value, boolean expires, int block) {
            if (expires ? value.id != id || block < value.written || block - value.written >= 4 : value != this)
                throw new IllegalStateException("Wrong or stale value.");
        }
    }

    public static void main(String[] args) throws Exception {
        int workers = Integer.parseInt(args[1]);
        int rounds = args.length > 3 ? Integer.parseInt(args[3]) : 11;
        boolean expires = switch (args[2]) {
            case "weight" -> false;
            case "weight-ttl" -> true;
            default -> throw new IllegalArgumentException("Expected weight or weight-ttl.");
        };
        var pool = new HashMap<Integer, Key>();
        Key[] requests;
        try (var stream = Files.lines(Path.of(args[0]))) {
            requests = stream.map(s -> pool.computeIfAbsent(Integer.parseInt(s),
                    ignored -> new Key(pool.size(), -1))).toArray(Key[]::new);
        }
        if (requests.length != BLOCKS * SIZE || workers < 1 || workers > 128)
            throw new IllegalArgumentException("Expected 16 blocks of 65,536 requests and 1 to 128 workers.");
        long checksum = Arrays.stream(requests).mapToLong(Key::id).sum();

        System.out.println("round,hits,misses,checksum,residents,weight,drops,expired,elapsedNs,extraDrains");
        for (int round = 0; round < rounds; round++) {
            var clock = new AtomicLong(-1);
            var builder = Caffeine.newBuilder().recordStats().maximumWeight(BUDGET)
                    .weigher((Key key, Key value) -> key.weight());
            if (expires)
                builder.ticker(() -> TimeUnit.SECONDS.toNanos(clock.get())).expireAfterWrite(Duration.ofSeconds(4));
            Cache<Key, Key> cache = builder.build();
            var barrier = new CyclicBarrier(workers, clock::incrementAndGet);
            var tasks = new ArrayList<FutureTask<Result>>();
            for (int w = 0; w < workers; w++) {
                int worker = w;
                var task = new FutureTask<>(() -> {
                    long hits = 0;
                    long sum = 0;
                    for (int block = 0; block < BLOCKS; block++) {
                        barrier.await(30, TimeUnit.SECONDS);
                        int first = block * SIZE + SIZE * worker / workers;
                        int end = block * SIZE + SIZE * (worker + 1) / workers;
                        for (int i = first; i < end; i++) {
                            Key key = requests[i];
                            Key value = cache.getIfPresent(key);
                            if (value == null) cache.put(key, expires ? new Key(key.id(), block) : key);
                            else {
                                key.check(value, expires, block);
                                hits++;
                            }
                            sum += key.id();
                        }
                    }
                    return new Result(hits, sum);
                });
                tasks.add(task);
            }
            var threads = tasks.stream().map(Thread::new).toList();
            long start = System.nanoTime();
            for (var thread : threads) thread.start();
            long hits = 0;
            long sum = 0;
            for (var task : tasks) {
                Result result = task.get(60, TimeUnit.SECONDS);
                hits += result.hits();
                sum += result.sum();
            }
            for (var thread : threads) thread.join();
            cache.cleanUp();
            long elapsed = System.nanoTime() - start;
            var stats = cache.stats();
            long count = 0;
            long weight = 0;
            for (var pair : cache.asMap().entrySet()) {
                pair.getKey().check(pair.getValue(), expires, BLOCKS - 1);
                weight += pair.getKey().weight();
                count++;
            }
            long misses = requests.length - hits;
            int extraDrains = 0;
            while (expires && count < cache.estimatedSize() && extraDrains < BUDGET / 64) {
                cache.cleanUp();
                extraDrains++;
            }
            if (count <= 0 || count >= BUDGET || count != cache.estimatedSize() || weight > BUDGET
                    || weight != cache.policy().eviction().orElseThrow().weightedSize().orElseThrow()
                    || sum != checksum || stats.hitCount() != hits || stats.missCount() != misses)
                throw new IllegalStateException("Replay mismatch.");
            System.out.println(round + "," + hits + "," + misses + "," + sum + "," + count + "," + weight
                    + ",,," + elapsed + "," + extraDrains);
        }
    }
}
