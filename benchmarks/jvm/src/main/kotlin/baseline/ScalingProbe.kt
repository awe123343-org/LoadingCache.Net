package baseline

import com.github.benmanes.caffeine.cache.CacheLoader
import com.github.benmanes.caffeine.cache.Caffeine
import com.github.benmanes.caffeine.cache.LoadingCache
import com.google.common.cache.CacheBuilder
import com.google.common.cache.CacheLoader as GuavaLoader
import com.google.common.cache.LoadingCache as GuavaCache
import java.nio.file.Files
import java.nio.file.Path
import java.time.Duration
import java.util.concurrent.CountDownLatch
import java.util.concurrent.FutureTask
import java.util.concurrent.atomic.AtomicLong

/** Single-process controls for nested loads, resident counts and mixed request streams. */
object ScalingProbe {
    fun run(args: Array<String>) {
        val mixed = args.size in 8..10 && args[1] in setOf("stream-get", "stream-put")
        val direct = mixed && args[0] == "caffeine-direct"
        require((args.size == 7 || mixed) && (direct || args[0] in setOf("caffeine", "guava"))) {
            "scaling caffeine|guava nested|trace|resident|stream-get|stream-put size warmups runs (fanout warm|cold) | (file minimumWarmupMs) | (count|observed durationMs) | (workers additions [readsPerAddition [ttl|tti|weight|weight-ttl|eviction] [shared]]). Use caffeine-direct only with readsPerAddition."
        }
        val caffeine = direct || args[0] == "caffeine"
        val size = args[2].toInt()
        val warmups = args[3].toInt()
        val runs = args[4].toInt()
        require(size in 1..1_048_576 && warmups in 0..100 && runs in 1..100)
        val header = "warmup,operations,hits,misses,backendCalls,checksum,residents,foregroundNs,inclusiveNs"
        println(if (mixed) "$header,evictions" else header)
        when (args[1]) {
            "stream-get",
            "stream-put",
            -> {
                val workers = args[5].toInt()
                val additions = args[6].toInt()
                val reads = args.getOrNull(7)?.toInt()
                require(workers in 1..128 && additions in workers..16_777_216)
                require(reads == null || reads in 0..1024)
                val shared = args.last() == "shared"
                val length = if (shared) args.size - 1 else args.size
                require(length <= 9)
                val feature = if (length == 9) args[8] else null
                require(
                    feature == null || (caffeine && feature in setOf("ttl", "tti", "weight", "weight-ttl", "eviction")),
                )
                if (shared) require(caffeine && reads != null && reads > 0 && size >= 8 && size.countOneBits() == 1)
                val test = Stream(size, workers, additions, args[1] == "stream-get", reads, feature, shared)
                repeat(warmups + runs) { test.sample(caffeine, direct, it < warmups) }
            }

            "resident" -> {
                val durationMs = args[6].toInt()
                require(args[5] in setOf("observed", "count") && durationMs in 1..10_000 && size.countOneBits() == 1)
                val test = Resident(size, args[5] == "count", durationMs, warmups, runs)
                if (caffeine) {
                    val cache = Caffeine.newBuilder().maximumSize(size.toLong()).build<Any, Int>()
                    test.measure(cache::put, cache::getIfPresent, cache::estimatedSize, cache::cleanUp)
                } else {
                    val cache =
                        CacheBuilder.newBuilder().maximumSize(size.toLong()).concurrencyLevel(1).build<Any, Int>()
                    test.measure(cache::put, cache::getIfPresent, cache::size, cache::cleanUp)
                }
            }

            "nested" -> {
                val fanout = args[5].toInt()
                require(fanout in 1..16 && args[6] in setOf("warm", "cold"))
                val test = Nested(caffeine, size, fanout, args[6] == "cold")
                repeat(warmups + runs) { test.sample(it < warmups) }
            }

            "trace" -> {
                val minimumMs = args[6].toInt()
                require(minimumMs in 0..60_000)
                val test = Trace(caffeine, size, Path.of(args[5]))
                val start = System.nanoTime()
                var warmed = 0
                while (warmed < warmups || System.nanoTime() - start < minimumMs * 1_000_000L) {
                    test.sample(true)
                    warmed++
                }
                repeat(runs) { test.sample(false) }
            }

            else -> error("Unknown scenario")
        }
    }

    private class Resident(
        val size: Int,
        val countOnly: Boolean,
        val durationMs: Int,
        val warmups: Int,
        val runs: Int,
    ) {
        private val keys = Array<Any>(size) { it }

        inline fun measure(
            put: (Any, Int) -> Unit,
            get: (Any) -> Int?,
            count: () -> Long,
            clean: () -> Unit,
        ) {
            for (i in keys.indices) put(keys[i], i + 1)
            clean()
            check(count() == size.toLong())
            val batch = if (countOnly) 64 else 4096
            repeat(warmups + runs) { iteration ->
                var operations = 0L
                var sum = 0L
                val start = System.nanoTime()
                do {
                    val offset = operations.toInt()
                    if (countOnly) {
                        repeat(batch) { sum += count() }
                    } else {
                        for (i in 0 until batch) {
                            if ((i and 255) == 0) sum += count()
                            sum += checkNotNull(get(keys[(offset + i) and (size - 1)]))
                        }
                    }
                    operations += batch
                } while (System.nanoTime() - start < durationMs * 1_000_000L)
                val end = System.nanoTime()
                clean()
                val drained = System.nanoTime()
                val tail = operations % size
                val expected =
                    if (countOnly) {
                        operations * size
                    } else {
                        operations / size * size * (size + 1L) / 2 + tail * (tail + 1) / 2 + operations / 256 * size
                    }
                val residents = count()
                check(sum == expected && residents == size.toLong())
                val hits = if (countOnly) 0L else operations
                println(
                    listOf(iteration < warmups, operations, hits, 0, 0, sum, residents, end - start, drained - start)
                        .joinToString(","),
                )
            }
            for (i in keys.indices) check(get(keys[i]) == i + 1)
        }
    }

    private class Nested(useCaffeine: Boolean, val size: Int, val fanout: Int, val cold: Boolean) {
        private val capacity = (fanout + 1) * size
        private val parents = List(size) { it }
        private val children = List(fanout) { group -> List(size) { key -> (group + 1) * size + key } }
        private val caffeine: LoadingCache<Int, Int>?
        private val guava: GuavaCache<Int, Int>?
        private var calls = 0

        init {
            if (useCaffeine) {
                guava = null
                caffeine =
                    Caffeine.newBuilder()
                        .maximumSize(capacity.toLong())
                        .recordStats()
                        .build(
                            object : CacheLoader<Int, Int> {
                                override fun load(key: Int): Int = error("Unexpected single load")

                                override fun loadAll(keys: Set<Int>): Map<Int, Int> = batch(keys)
                            },
                        )
            } else {
                caffeine = null
                // Avoid segment imbalance at exactly full occupancy.
                guava =
                    CacheBuilder.newBuilder()
                        .maximumSize(capacity.toLong())
                        .concurrencyLevel(1)
                        .recordStats()
                        .build(
                            object : GuavaLoader<Int, Int>() {
                                override fun load(key: Int): Int = error("Unexpected single load")

                                override fun loadAll(keys: Iterable<Int>): Map<Int, Int> = batch(keys)
                            },
                        )
            }
            if (!cold) {
                val map = caffeine?.asMap() ?: checkNotNull(guava).asMap()
                for (key in size until capacity) map[key] = key + 1
            }
        }

        private fun getAll(keys: List<Int>) = caffeine?.getAll(keys) ?: checkNotNull(guava).getAll(keys)

        private fun batch(keys: Iterable<Int>): Map<Int, Int> {
            calls++
            if (keys.first() >= size) return keys.associateWith { it + 1 }
            val sums = IntArray(size)
            for (group in children) {
                val data = getAll(group)
                check(data.size == size)
                for (i in sums.indices) sums[i] += data.getValue(group[i])
            }
            return keys.associateWith { sums[it] }
        }

        private fun clean() = caffeine?.cleanUp() ?: checkNotNull(guava).cleanUp()

        private fun hits() = caffeine?.stats()?.hitCount() ?: checkNotNull(guava).stats().hitCount()

        private fun misses() = caffeine?.stats()?.missCount() ?: checkNotNull(guava).stats().missCount()

        fun sample(warmup: Boolean) {
            val map = caffeine?.asMap() ?: checkNotNull(guava).asMap()
            if (calls > 0) {
                for (key in 0 until (if (cold) capacity else size)) check(map.remove(key) != null)
            }
            clean()
            check(map.size == if (cold) 0 else capacity - size)
            calls = 0
            val initialHits = hits()
            val initialMisses = misses()
            val start = System.nanoTime()
            val result = getAll(parents)
            val end = System.nanoTime()
            clean()
            val drained = System.nanoTime()

            val hits = hits() - initialHits
            val misses = misses() - initialMisses
            check(hits == (if (cold) 0L else (size * fanout).toLong()) && misses == capacity - hits)
            check(result.size == size && map.size == capacity && calls == if (cold) 1 + fanout else 1)
            var checksum = 0L
            for (key in parents) {
                val expected = fanout * (key + 1) + size * fanout * (fanout + 1) / 2
                check(result[key] == expected)
                checksum += expected
            }
            for ((key, value) in map) {
                check(key in 0 until capacity && value == if (key < size) result.getValue(key) else key + 1)
            }
            println(
                listOf(warmup, size, hits, misses, calls, checksum, map.size, end - start, drained - start)
                    .joinToString(","),
            )
        }
    }

    private class StreamKey(val id: Int) {
        var calls = 0

        override fun hashCode(): Int = id
    }

    private class Stream(
        val capacity: Int,
        val workers: Int,
        val additions: Int,
        val load: Boolean,
        val readsPerAddition: Int?,
        val feature: String?,
        val sharedReads: Boolean,
    ) {
        private val keys = Array(additions) { StreamKey(it) }

        fun sample(caffeine: Boolean, direct: Boolean, warmup: Boolean) {
            if (caffeine) {
                val builder = Caffeine.newBuilder()
                val callbacks = AtomicLong()
                val weighted = feature == "weight" || feature == "weight-ttl"
                if (weighted) {
                    builder.maximumWeight(2L * capacity).weigher<Any, Any> { _, _ -> 2 }
                } else {
                    builder.maximumSize(capacity.toLong())
                }
                when (feature) {
                    "ttl",
                    "weight-ttl",
                    -> builder.expireAfterWrite(Duration.ofHours(1))

                    "tti" -> builder.expireAfterAccess(Duration.ofHours(1))

                    "eviction" ->
                        builder.evictionListener<StreamKey, StreamKey> { _, _, _ -> callbacks.incrementAndGet() }
                }
                if (readsPerAddition != null) builder.recordStats()
                if (direct) builder.executor(Runnable::run)
                val cache =
                    builder.build<StreamKey, StreamKey> { key ->
                        key.calls++
                        key
                    }
                measure(
                    warmup,
                    cache::get,
                    cache::getIfPresent,
                    cache::put,
                    cache::cleanUp,
                    { cache.asMap().size },
                ) { hits, misses, calls ->
                    val stats = cache.stats()
                    check(stats.hitCount() == hits && stats.missCount() == misses)
                    check(stats.loadSuccessCount() == calls && stats.loadFailureCount() == 0L)
                    if (weighted) {
                        check(cache.policy().eviction().orElseThrow().weightedSize().asLong == 2L * capacity)
                    }
                    if (feature == "eviction") check(callbacks.get() == stats.evictionCount())
                    stats.evictionCount()
                }
            } else {
                val builder = CacheBuilder.newBuilder().maximumSize(capacity.toLong())
                if (readsPerAddition != null) builder.recordStats()
                val cache =
                    builder.build(
                        object : GuavaLoader<StreamKey, StreamKey>() {
                            override fun load(key: StreamKey): StreamKey {
                                key.calls++
                                return key
                            }
                        },
                    )
                measure(
                    warmup,
                    cache::getUnchecked,
                    cache::getIfPresent,
                    cache::put,
                    cache::cleanUp,
                    { cache.asMap().size },
                ) { hits, misses, calls ->
                    val stats = cache.stats()
                    check(stats.hitCount() == hits && stats.missCount() == misses)
                    check(stats.loadSuccessCount() == calls && stats.loadExceptionCount() == 0L)
                    stats.evictionCount()
                }
            }
        }

        private data class Result(val sum: Long, val hits: Long, val misses: Long)

        private inline fun measure(
            warmup: Boolean,
            crossinline get: (StreamKey) -> StreamKey,
            crossinline present: (StreamKey) -> StreamKey?,
            crossinline put: (StreamKey, StreamKey) -> Unit,
            clean: () -> Unit,
            count: () -> Int,
            validate: (Long, Long, Long) -> Long,
        ) {
            val reads = readsPerAddition ?: 0
            // Give shared readers identical seed keys before eviction starts.
            val shared = if (sharedReads) Array(capacity / 8) { StreamKey(it.inv()) } else null
            repeat(if (shared == null) 2 * capacity else capacity) {
                val key = shared?.getOrNull(it) ?: StreamKey(it.inv())
                put(key, key)
            }
            clean()
            val seedHits = (shared?.size ?: 0) * 2
            if (shared != null) {
                repeat(seedHits) {
                    val key = shared[it and (shared.size - 1)]
                    check(present(key) === key)
                    // Fit both read buffers so the timed run starts with a hot set.
                    if (it and 15 == 15) clean()
                }
                clean()
            }
            check(count() == capacity)
            val before = if (readsPerAddition == null) 0L else validate(seedHits.toLong(), 0, 0)
            val ready = CountDownLatch(workers)
            val start = CountDownLatch(1)
            val tasks =
                Array(workers) { worker ->
                    val from = (worker * additions.toLong() / workers).toInt()
                    val to = ((worker + 1L) * additions / workers).toInt()
                    FutureTask {
                        var state = 20261219 + worker
                        var mask = 0
                        var sum = 0L
                        var hits = 0L
                        var misses = 0L
                        ready.countDown()
                        start.await()
                        for (index in from until to) {
                            val key = keys[index]
                            if (load) check(get(key) === key) else put(key, key)
                            sum += key.id
                            if (reads == 0) continue
                            // Same worker-local recent range and 32-bit sequence as ScalingProbe on .NET.
                            if (mask < 31 && index - from >= mask * 2 + 1) mask = mask * 2 + 1
                            repeat(reads) {
                                state = state * 1664525 + 1013904223
                                val lookup =
                                    if (shared == null) {
                                        keys[index - ((state ushr 20) and mask)]
                                    } else {
                                        shared[(state ushr 8) and (shared.size - 1)]
                                    }
                                val value = present(lookup)
                                if (value == null) {
                                    misses++
                                } else {
                                    check(value === lookup)
                                    hits++
                                }
                            }
                        }
                        Result(sum, hits, misses)
                    }
                }
            tasks.forEach { Thread(it).start() }
            ready.await()
            val begin = System.nanoTime()
            start.countDown()
            for (task in tasks) task.get()
            val end = System.nanoTime()
            clean()
            val drained = System.nanoTime()
            val residents = count()
            val checksum = tasks.sumOf { it.get().sum }
            val hits = tasks.sumOf { it.get().hits }
            val misses = tasks.sumOf { it.get().misses }
            val lookups = additions.toLong() * reads
            check(hits + misses == lookups)
            check(checksum == (additions - 1L) * additions / 2 && residents == capacity)
            for (key in keys) {
                check(key.calls == if (load) 1 else 0)
                key.calls = 0
            }
            val calls = if (load) additions.toLong() else 0L
            val columns =
                listOf(
                    warmup,
                    additions + lookups,
                    hits,
                    calls + misses,
                    calls,
                    checksum,
                    residents,
                    end - begin,
                    drained - begin,
                )
            val row = columns.joinToString(",")
            if (readsPerAddition == null) {
                println(row)
            } else {
                val evictions = validate(seedHits + hits, calls + misses, calls) - before
                check(evictions == additions.toLong())
                println("$row,$evictions")
            }
        }
    }

    private data class Key(val id: Int)

    private data class Payload(val id: Int, val version: Int)

    private class Trace(val useCaffeine: Boolean, val capacity: Int, file: Path) {
        private val ids = HashMap<Int, Int>()
        private val trace =
            Files.lines(file).use { input ->
                input.mapToInt { line -> ids.getOrPut(line.toInt()) { ids.size } }.toArray()
            }
        private val keys = Array(ids.size) { Key(it) }
        private val values = Array(ids.size) { Payload(it, 0) }

        init {
            require(trace.isNotEmpty())
        }

        fun sample(warmup: Boolean) {
            if (useCaffeine) {
                val cache = Caffeine.newBuilder().maximumSize(capacity.toLong()).recordStats().build<Key, Payload>()
                replay(
                    warmup = warmup,
                    get = cache::getIfPresent,
                    put = cache::put,
                    cleanUp = cache::cleanUp,
                    count = { cache.asMap().size },
                ) { hits, misses ->
                    check(cache.stats().hitCount() == hits && cache.stats().missCount() == misses)
                }
            } else {
                val cache = CacheBuilder.newBuilder().maximumSize(capacity.toLong()).recordStats().build<Key, Payload>()
                replay(
                    warmup = warmup,
                    get = cache::getIfPresent,
                    put = cache::put,
                    cleanUp = cache::cleanUp,
                    count = { cache.asMap().size },
                ) { hits, misses ->
                    check(cache.stats().hitCount() == hits && cache.stats().missCount() == misses)
                }
            }
        }

        private inline fun replay(
            warmup: Boolean,
            get: (Key) -> Payload?,
            put: (Key, Payload) -> Unit,
            cleanUp: () -> Unit,
            count: () -> Int,
            validate: (Long, Long) -> Unit,
        ) {
            var hits = 0L
            var misses = 0L
            var checksum = 0L
            val start = System.nanoTime()
            for (id in trace) {
                val value = get(keys[id])
                if (value == null) {
                    misses++
                    put(keys[id], values[id])
                } else {
                    check(value === values[id])
                    hits++
                }
                checksum += id
            }
            val end = System.nanoTime()
            cleanUp()
            val drained = System.nanoTime()
            val residents = count()
            check(hits + misses == trace.size.toLong() && residents <= capacity)
            validate(hits, misses)
            println(
                listOf(warmup, trace.size, hits, misses, misses, checksum, residents, end - start, drained - start)
                    .joinToString(","),
            )
        }
    }
}
