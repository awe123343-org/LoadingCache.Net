# Architecture decisions

The public API and the concurrency model evolved together. Start with
these decisions when changing how the engine publishes or retires values.

| Concern                                         | Decision                                                                                                                                                                         |
| ----------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| API and mapping identity                        | [Entry ownership](0018-entry-ownership.md)                                                                                                                                       |
| Independent mutations and clear                 | [Key stripes](0019-independent-key-writes.md)                                                                                                                                    |
| Weights, deadlines and listeners                | [Latest-state policy](0020-latest-state-policy.md)                                                                                                                               |
| Storage reuse, admission, notification transfer | [Entry lifetime](0021-admission-and-entry-lifetime.md)                                                                                                                           |
| Directory, expiry reuse and read replay         | [Concurrent replay](0022-directory-and-read-replay.md)                                                                                                                           |
| Weighted admission and variable renewal         | [Weighted reads, weight storage and deadline changes](0024-weighted-admission-and-renewal.md)                                                                                    |
| Policy quality and eviction                     | [Adaptive Window TinyLFU](0002-adaptive-policy.md)                                                                                                                               |
| Expiration                                      | [TimerWheel](0003-timer-wheel.md), [idle expiry](0016-bounded-tti-access-coalescing.md), [coarse TTL](0017-coarse-ttl-checks.md), [fixed limits](0023-fixed-expiration.md)       |
| Loading                                         | [Refresh and deadlines](0008-refresh-and-load-timeout.md), [bulk reservations](0009-bulk-flight-reservations.md), [opt-in limits](0015-opt-in-load-admission.md)                 |
| Dispatch and ownership                          | [Asynchronous removal](0004-notification-dispatch.md), [eviction and transforms](0012-notification-and-map-contracts.md), [leases](0011-native-pressure-dictionary-ownership.md) |
| Maintenance                                     | [Bounded writes](0013-bounded-write-maintenance.md), [read transport](0014-cas-read-transport.md), [striped counters](0007-striped-cache-counters.md)                            |
| Development                                     | [Runtime baseline](0001-framework-and-tooling.md), [annotations](0010-ide-api-annotations.md)                                                                                    |

Earlier records describe the implementation at the time of each decision.
For the current rules see [semantics](../semantics.md), [concurrency](../concurrency.md)
and [resource bounds](../resource-model.md).
