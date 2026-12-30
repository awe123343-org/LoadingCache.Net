import com.github.benmanes.caffeine.cache.Cache;
import com.github.benmanes.caffeine.cache.Caffeine;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Arrays;
import java.util.Locale;

// Hit quality only. Read the same Int32 requests exported by PublicShift.cs.
public final class PublicShift {
    public static void main(String[] args) throws Exception {
        boolean direct = switch (args[1]) {
            case "default" -> false;
            case "direct" -> true;
            default -> throw new IllegalArgumentException("Expected default or direct.");
        };
        Path directory = Path.of(args[0]);
        String[] shape = Files.readString(directory.resolve("shape.txt")).strip().split(" ");
        int n = Integer.parseInt(shape[0]);
        int blocks = Integer.parseInt(shape[1]);
        boolean cost = shape.length == 3 && shape[2].equals("cost");
        if (n <= 0 || (blocks != 3 && blocks != 12))
            throw new IllegalArgumentException("Invalid request dimensions");
        String[] features = blocks == 3 ? new String[] {"two", "mixed", "wide"} : new String[] {"mixed", "wide"};
        System.out.println("capacity,weight,trace,seed,hit,one,two,three,count,totalWeight"
                + (cost ? ",requested,loaded,evicted,samples,weightSum,weightPeak" : ""));
        try (var files = Files.list(directory)) {
            for (Path path : files.filter(p -> p.toString().endsWith(".bin")).sorted().toList()) {
                String name = path.getFileName().toString();
                int split = name.lastIndexOf('-');
                String trace = name.substring(0, split);
                int seed = Integer.parseInt(name.substring(split + 1, name.length() - 4));
                byte[] bytes = Files.readAllBytes(path);
                if (bytes.length != (long) blocks * 4 * n * Integer.BYTES)
                    throw new IllegalArgumentException("Incomplete request file " + name);
                int[] requests = new int[bytes.length / Integer.BYTES];
                ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN).asIntBuffer().get(requests);
                for (String feature : features)
                    replay(requests, n, trace, seed, feature, direct, cost);
            }
        }
    }

    private static void replay(int[] requests, int n, String trace, int seed, String feature,
                               boolean direct, boolean cost) {
        int budget = feature.equals("wide") ? 3 * n : 2 * n;
        var builder = Caffeine.newBuilder().maximumWeight(budget).recordStats()
                .weigher((Integer key, Integer value) -> weight(key, feature));
        if (direct)
            builder.executor(Runnable::run);
        Cache<Integer, Integer> cache = builder.build();
        int[] hits = new int[requests.length / (4 * n)];
        long requested = 0;
        long loaded = 0;
        long weightSum = 0;
        long weightPeak = 0;
        int samples = 0;
        for (int i = 0; i < requests.length; i++) {
            Integer key = requests[i];
            int units = cost ? weight(key, feature) : 0;
            requested += units;
            Integer value = cache.getIfPresent(key);
            if (value == null) {
                loaded += units;
                cache.put(key, key);
            } else if (!value.equals(key))
                throw new IllegalStateException("Wrong value");
            else
                hits[i / (4 * n)]++;
            if (cost && i >= 4 * n && (i & 1023) == 1023) {
                long outstanding = loaded - cache.stats().evictionWeight();
                weightSum += outstanding;
                weightPeak = Math.max(weightPeak, outstanding);
                samples++;
            }
        }
        cache.cleanUp();
        int sum = Arrays.stream(hits).sum();
        long weight = cache.asMap().keySet().stream().mapToLong(k -> weight(k, feature)).sum();
        if (cache.stats().hitCount() != sum || cache.stats().requestCount() != requests.length
                || (cost && loaded - cache.stats().evictionWeight() != weight)
                || weight > budget || weight != cache.policy().eviction().orElseThrow().weightedSize().orElseThrow())
            throw new IllegalStateException("Mismatched statistics or settled weight");
        double scale = 100.0 / (4 * n);
        int late = hits.length == 3 ? 2 : 4;
        double middle = Arrays.stream(hits, 1, late).average().orElseThrow();
        double last = Arrays.stream(hits, late, hits.length).average().orElseThrow();
        System.out.printf(Locale.ROOT, "%d,%s,%s,%d,%.3f,%.3f,%.3f,%.3f,%d,%d%s%n", n, feature, trace,
                seed, scale * sum / hits.length, scale * hits[0], scale * middle, scale * last, cache.estimatedSize(), weight,
                cost ? "," + requested + "," + loaded + "," + cache.stats().evictionWeight()
                        + "," + samples + "," + weightSum + "," + weightPeak : "");
    }

    private static int weight(int id, String feature) {
        int hash = id * 0x9e3779b9;
        int bucket = hash >>> 28;
        return switch (feature) {
            case "two" -> 2;
            case "wide" -> (hash >>> 25) == 0 ? 257 : 1;
            case "mixed" -> bucket == 0 ? 0 : bucket <= 12 ? 1 : bucket <= 14 ? 4 : 12;
            default -> throw new IllegalArgumentException(feature);
        };
    }
}
