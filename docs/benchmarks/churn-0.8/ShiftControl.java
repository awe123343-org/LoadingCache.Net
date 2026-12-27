import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import java.nio.file.Files;
import java.nio.file.Path;
import java.time.Duration;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.concurrent.CyclicBarrier;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;

public final class ShiftControl {
    private static final int SIZE = 65_536;
    private static final int WORKERS = 10;

    private record Key(int id) {}
    private record Result(long hits, long sum) {}

    public static void main(String[] args) throws Exception {
        int[] ids = Files.readAllLines(Path.of(args[0])).stream().mapToInt(Integer::parseInt).toArray();
        if (ids.length != 16 * SIZE) throw new IllegalArgumentException("Expected 16 blocks of 65,536 requests.");
        Key[] pool = new Key[Arrays.stream(ids).max().orElseThrow() + 1];
        Key[] requests = new Key[ids.length];
        // Match the first-occurrence numbering used by both trace probes.
        int next = 0;
        for (int i = 0; i < ids.length; i++) {
            int id = ids[i];
            if (pool[id] == null) pool[id] = new Key(next++);
            requests[i] = pool[id];
        }
        long checksum = Arrays.stream(requests).mapToLong(Key::id).sum();
        System.out.println("round,hits,misses,checksum,residents,drops");
        for (int round = 0; round < 11; round++) {
            var builder = Caffeine.newBuilder().recordStats();
            switch (args[1]) {
                case "ttl" -> builder.maximumSize(SIZE).expireAfterWrite(Duration.ofHours(1));
                case "tti" -> builder.maximumSize(SIZE).expireAfterAccess(Duration.ofHours(1));
                case "weight" -> builder.maximumWeight(2 * SIZE).weigher((k, v) -> 2);
                default -> throw new IllegalArgumentException("Choose ttl, tti or weight.");
            }
            Cache<Key, Key> cache = builder.build();
            var barrier = new CyclicBarrier(WORKERS);
            var tasks = new ArrayList<FutureTask<Result>>();
            for (int w = 0; w < WORKERS; w++) {
                int worker = w;
                var task = new FutureTask<>(() -> {
                    long hits = 0;
                    long sum = 0;
                    for (int start = 0; start < requests.length; start += SIZE) {
                        barrier.await(30, TimeUnit.SECONDS);
                        int end = start + SIZE * (worker + 1) / WORKERS;
                        for (int i = start + SIZE * worker / WORKERS; i < end; i++) {
                            Key key = requests[i];
                            Key value = cache.getIfPresent(key);
                            if (value == null) cache.put(key, key);
                            else if (value != key) throw new IllegalStateException("Wrong value.");
                            else hits++;
                            sum += key.id();
                        }
                    }
                    return new Result(hits, sum);
                });
                tasks.add(task);
                new Thread(task).start();
            }
            long hits = 0;
            long sum = 0;
            for (var task : tasks) {
                Result result = task.get(60, TimeUnit.SECONDS);
                hits += result.hits();
                sum += result.sum();
            }
            cache.cleanUp();
            long count = cache.estimatedSize();
            long misses = requests.length - hits;
            var stats = cache.stats();
            var weightedSize = cache.policy().eviction().orElseThrow().weightedSize();
            long expectedWeight = count * (args[1].equals("weight") ? 2 : 1);
            if (count <= 0 || count > SIZE || sum != checksum || stats.hitCount() != hits
                    || stats.missCount() != misses || weightedSize.orElse(count) != expectedWeight) {
                throw new IllegalStateException("Replay mismatch.");
            }
            System.out.println(round + "," + hits + "," + misses + "," + sum + "," + count + ",");
        }
    }
}
