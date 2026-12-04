# Why the 7.x defects cluster, and what would make the library simpler

A working document for deciding what 7.4.0 and 8.0 should change. It is not a record of how the code works; when a decision is made, the result belongs in the subsystem page it affects and this page shrinks.

## The evidence

The 7.3.1 and 7.4.0 milestones held 70 issues on 2026-11-29: 19 in 7.3.1, 51 in 7.4.0. All but two (#2048, #1688) were written by Claude under Luke's direction, and at least 38 say they were found by reviewing a pull request, often an unreleased fix. Review of #2081 alone produced seven (#2115-#2121), review of #2179's fix six, and more than 25 were filed between 2026-11-26 and 2026-11-28. About 15 were confirmed by reading code rather than by running anything.

So the count measures review effort as much as defect density. Most of these need a broken or hostile peer, a narrow race, or an unusual configuration, and no user has reported them.

Users report a different set. Since mid-2025 they filed about 25 bugs, in four clusters:

| Cluster | User-filed issues |
|---|---|
| Connection and channel lifecycle, shutdown, cancellation | #1871, #1884, #1888, #1921, #1928, #1999, #2006 |
| Topology recovery | #1904, #1905, #1915, #1993 |
| Publisher-confirmation tracking and its semaphore | #1865, #1900, #1924, #1933 |
| Other | #1952, #2068, #2080 |

No user has reported a settings-copy, wire-codec or ambient-context defect outside tracing.

## Root causes

Grouping the audit issues by cause, with each issue counted once:

| Cause | Issues |
|---|---|
| Lifecycle as flags and close reasons: several shutdown paths each do part of the work, callbacks run on the receive loop, and a timed-out RPC is treated as not having run | #2096, #2102, #2109-#2111, #2113-#2118, #2124, #2133-#2135, #2206, #2073 |
| The recorded topology re-implements broker semantics: what a delete removes is written out in each cascade loop, and recovery reads records that a handler can change | #2147, #2180-#2183, #2119-#2121, #2153, #2190, #2094, #1995, #2020 |
| Frame and field reading and encoding | #2106, #2112, #2179, #2187-#2189, #2192 |
| Ownership of pooled buffers and sockets on exception paths | #2101, #2170, #2176, #2177, #2191 |
| Ambient context reaching long-lived loops, and application code run unguarded | #2154, #2196-#2199 |
| Settings with sentinel values, copied field by field before the connection snapshot | #2127, #2129, #2175, #2195 |
| Standalone defects outside these patterns | #2016, #2132 |
| Not defects: policy, enhancements, packaging, process | #2040, #2042, #2107, #2139, #2145, #2151, #2159, #2167, #2172, #2173, #2208, #1970, #2008, #2048, #1688, #2095, #2126 |

Three mechanisms run through the defect rows:

- **The same rule is written in several places.** A fix lands in one copy and the next review finds the sibling: #2101 led to #2170, the exchange-delete cascade fix led to #2180 and #2181, and the binding loop's snapshot (#2147) led to #2182.
- **Invariants are kept by convention.** A port of -1 means "follow the TLS setting", a body limit of 0 means two different things to the frame check and the body check (#2173), and a caller that has handed over a body owner relies on every rejection path disposing it. None of these is a type or has a single owner.
- **Application code can run, and the peer can answer, at any point.** Handlers run with the recorded-entities semaphore released, callbacks run on the receive loop, and late replies arrive after timeouts. This is old: the async dispatcher dates from 2017 and `ConsumerDispatchConcurrency` from 2020, and 6.x already had a main-loop thread, heartbeat timers and application threads calling into a channel. The 7.x move to async made these interleavings more frequent rather than introducing them.

Some defects came from 7.x fixes themselves: #2073 from #2017, #2120 from #2081.

## What not to conclude

- **That the library is failing in production at this rate.** Nothing measures that, and the user-filed clusters are smaller and different.
- **That fixing every audit finding standalone is the way to reduce defects.** Each standalone fix is another copy for the next review to find a sibling of. 7.3.1 keeps the audit-only fixes already made (#2179-#2182, #2188, #2189); a rule of "fix only what users hit" applies from here on, if it is adopted.
- **That a field-survives-the-copy test would have prevented the settings bugs.** It would have caught #2127, a dropped field. #2129 and #2175 are about what "unset" means when a value transfers, and #2175 only shows when `Ssl` changes after the assignment.
- **That settings need an immutable snapshot.** `CreateConnectionAsync` already builds a readonly `ConnectionConfig` and clones the TLS options and endpoints. The settings bugs are in the setters that run before it.
- **That records should be written only after the broker confirms.** Declares and binds already record after the RPC returns; only unbinds forget first (#2183). With `noWait` there is no confirmation, and #2126 step 4 holds that a timed-out RPC may have run, in which case not recording it would lose it on recovery.

## Options

Ordered by how directly they address the clusters users report.

1. **Carry out #2126.** Explicit protocol and lifecycle states, one shutdown routine, callbacks on per-channel queues off the receive loop. This is the lifecycle cluster, audit and user-filed alike. Its step 0, a shared fake frame handler and hostile peer, replaces the one-off fakes each issue has written so far (`TestSaslChallengeLimit`, `TestConnectionStartTimeout`, `ConsumeOkSwallowingProxy`, `TestShutdownCauseAfterWriteFailure`).
2. **Give publisher-confirmation tracking one owner.** Four user-filed semaphore bugs say this area has the same shape as lifecycle. It has no row in the audit grouping because no recent review looked at it.
3. **Make the topology record one model.** Broker delete semantics in one place, recovery reading each record when it reaches it (#2203 does this for exchanges), and differential tests that apply each operation to a broker and to the record and compare through the management API. The Java client keeps one binding-removal helper and removes bindings by source, which is #2180; it also ignores the destination kind, which is #2181, so differences should be raised on both clients.
4. **Decide what to deprecate rather than rewrite.** Client-side topology recovery and dispatch concurrency above 1 are the two features most of the recovery and ordering issues depend on. Marking either for change or removal in 8.0 is cheaper than hardening it, if users can do without it. This needs usage data, and a view on how much to invest in this 0-9-1 client against the AMQP 1.0 client.
5. **Two shared helpers:** one starts a long-lived loop with no ambient context, one invokes application code guarded and logged, never on the receive loop. Starting loops without the creator's `AsyncLocal` state changes what consumer callbacks see (#2197), so it needs a release note and probably a switch.
6. **Codec hardening, after the above:** bounded readers, encodings checked against the Java client's and the broker's, a fuzzer on the frame and table readers. No user has reported a codec defect.

## Bounding the refactor

A large refactor is itself a source of regressions, and the 7.x fixes that created #2073 and #2120 show the pattern. Each #2126 step ships behind the shadow state machine with the old path still in place, has a revert point, and runs the integration suite against `main` as a control before merging. If regressions found after a step outnumber the defects it closes, the next step waits.

## Decided

- 7.3.1 keeps the fixes already made for it, audit-only ones included (2026-11-30).

## Open questions

1. Should the backlog be ordered by user reports rather than audit volume, and should standalone audits pause while #2126 is under way?
2. Should 7.x mark client-side topology recovery or dispatch concurrency above 1 for change or removal in 8.0?
3. Should the Java client's recovery code be the reference for the cascade rules?
4. What measurement says the refactor is causing more regressions than it fixes?
