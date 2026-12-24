package com.github.benmanes.caffeine.cache;

import java.nio.file.Files;
import java.nio.file.Path;
import java.util.HashMap;

// Compare policy decisions at equal capacity. No timing.
public class OrderedTrace {
    static final int LIMIT = 65_536;
    record Key(int id) {}
    record Value(int id) {}

    public static void main(String[] args) throws Exception {
        var ids = new HashMap<Integer, Integer>();
        int[] trace;
        try (var lines = Files.lines(Path.of(args[0]))) {
            trace = lines.mapToInt(line -> ids.computeIfAbsent(
                    Integer.parseInt(line), ignored -> ids.size())).toArray();
        }
        if (trace.length != 16 * LIMIT) throw new AssertionError("Input length");
        var keys = new Key[ids.size()];
        var values = new Value[ids.size()];
        for (int i = 0; i < keys.length; ++i) {
            keys[i] = new Key(i);
            values[i] = new Value(i);
        }
        System.out.println("mode,round,block,hits,misses,checksum,observations,entries,peak,window");
        for (var mode : new String[] {"default", "direct", "strict"}) {
            boolean strict = mode.equals("strict");
            for (int round = 1; round <= 4; ++round) {
                var builder = Caffeine.newBuilder().maximumSize(LIMIT).recordStats();
                if (!mode.equals("default")) builder.executor(Runnable::run);
                Cache<Key, Value> cache = builder.build();
                var local = (BoundedLocalCache<?, ?>) ((LocalManualCache<?, ?>) cache).cache();
                long total = 0;
                for (int block = 0; block < 16; ++block) {
                    long hits = 0, sum = 0, entries = 0, peak = 0;
                    for (int i = 0; i < LIMIT; ++i) {
                        int id = trace[block * LIMIT + i];
                        var value = cache.getIfPresent(keys[id]);
                        if (value != null) {
                            if (value != values[id]) throw new AssertionError("Value mismatch");
                            ++hits;
                        } else {
                            cache.put(keys[id], values[id]);
                        }
                        sum += id;
                        if (strict) cache.cleanUp();
                        if (((i + 1) & 255) == 0) {
                            long count = cache.estimatedSize();
                            entries += count;
                            peak = Math.max(peak, count);
                        }
                    }
                    if (strict && peak > LIMIT) throw new AssertionError("Capacity mismatch");
                    total += hits;
                    System.out.printf("%s,%d,%d,%d,%d,%d,%d,%d,%d,%d%n",
                            mode, round, block, hits, LIMIT - hits, sum, LIMIT / 256, entries, peak, local.windowMaximum());
                }
                cache.cleanUp();
                var stats = cache.stats();
                long replayed = local.readBuffer.reads();
                if (replayed != local.readBuffer.writes() || replayed > total) {
                    throw new AssertionError("Unexpected read coverage");
                }
                System.err.printf("%s,%d,%d,%d%n", mode, round, total, replayed);
                if (cache.estimatedSize() > LIMIT || stats.hitCount() != total
                        || stats.missCount() != trace.length - total
                        || stats.evictionCount() + cache.estimatedSize() != stats.missCount()) {
                    throw new AssertionError("Invalid totals");
                }
            }
        }
    }
}
