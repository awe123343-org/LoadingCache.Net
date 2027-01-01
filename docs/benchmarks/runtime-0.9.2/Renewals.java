import com.github.benmanes.caffeine.cache.AsyncLoadingCache;
import com.github.benmanes.caffeine.cache.Caffeine;
import com.sun.management.OperatingSystemMXBean;
import com.sun.management.ThreadMXBean;
import java.lang.management.ManagementFactory;
import java.time.Duration;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.CompletableFuture;

public final class Renewals {
    private record Item(int id) {}

    public static void main(String[] args) {
        Locale.setDefault(Locale.ROOT);
        int size = Integer.parseInt(args[0]);
        int count = Integer.parseInt(args[1]);
        int rounds = Integer.parseInt(args[2]);
        if (size < 1 || count < 1 || rounds < 1 || count % (2L * size) != 0) throw new IllegalArgumentException();
        var cpu = ManagementFactory.getPlatformMXBean(OperatingSystemMXBean.class);
        var memory = ManagementFactory.getPlatformMXBean(ThreadMXBean.class);
        if (!memory.isThreadAllocatedMemoryEnabled() || cpu.getProcessCpuTime() < 0)
            throw new IllegalStateException("Process diagnostics unavailable");
        System.err.println(Runtime.version());
        var first = new Item[size];
        var second = new Item[size];
        Arrays.setAll(first, Item::new);
        Arrays.setAll(second, i -> new Item(~i));
        System.out.println("kind,mode,n,round,ns,bytes,cpu");
        for (String kind : args[3].split(",")) {
            var builder = Caffeine.newBuilder().maximumWeight(2L * size)
                .weigher((key, value) -> 2).recordStats();
            switch (kind) {
                case "plain" -> {}
                case "ttl" -> builder.expireAfterWrite(Duration.ofHours(1));
                case "tti" -> builder.expireAfterAccess(Duration.ofHours(1));
                case "combined" -> builder.expireAfterWrite(Duration.ofHours(1)).expireAfterAccess(Duration.ofHours(1));
                default -> throw new IllegalArgumentException(kind);
            }
            AsyncLoadingCache<Item, Item> async = builder.buildAsync(
                (key, executor) -> CompletableFuture.completedFuture(key));
            var cache = async.synchronous();
            for (Item key : first) cache.put(key, key);
            cache.cleanUp();
            for (String mode : args[4].split(",")) {
                if (!mode.equals("write") && !mode.equals("read") && !mode.equals("both"))
                    throw new IllegalArgumentException(mode);
                boolean read = !mode.equals("write");
                boolean write = !mode.equals("read");
                for (int round = 0; round < rounds; round++) {
                    long bytes = memory.getTotalThreadAllocatedBytes();
                    long processor = cpu.getProcessCpuTime();
                    long begin = System.nanoTime();
                    for (int rep = 0; rep < count / size; rep++) {
                        Item[] values = (rep & 1) == 0 ? second : first;
                        if (write)
                            for (int i = 0; i < size; i++) cache.put(first[i], values[i]);
                        if (read)
                            for (int i = 0; i < size; i++)
                                if (cache.getIfPresent(first[i]) != (write ? values[i] : first[i]))
                                    throw new IllegalStateException("Wrong value");
                    }
                    cache.cleanUp();
                    long elapsed = System.nanoTime() - begin;
                    processor = cpu.getProcessCpuTime() - processor;
                    bytes = memory.getTotalThreadAllocatedBytes() - bytes;
                    if (cache.estimatedSize() != size || async.getIfPresent(first[0]).getNow(null) != first[0])
                        throw new IllegalStateException("Wrong resident future");
                    System.out.printf("%s,%s,%d,%d,%.3f,%.3f,%.3f%n", kind, mode, size, round,
                        (double) elapsed / count, (double) bytes / count, (double) processor / count);
                }
            }
        }
    }
}
