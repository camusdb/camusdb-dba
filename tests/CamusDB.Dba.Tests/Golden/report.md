# CamusDB DBA report: test

Generated 2026-10-11T00:00:00Z. History since 2026-10-01T00:00:00Z.

## Nodes

| Node | Reachable | Views | Data free | Last snapshot |
|---|---|---|---|---|
| n1 | yes | EngineStats, Variables, SlowQueries, StatementStats, IndexUsage, NodeStats, RunningQueries, Transactions, Partitions | 9% | 2026-10-11T00:00:00Z |
| n2 | yes | EngineStats, Variables, SlowQueries, StatementStats, IndexUsage, NodeStats, RunningQueries, Transactions, Partitions | 60% | 2026-10-11T00:00:00Z |
| n3 | **no** | None | — | 2026-10-11T00:00:00Z |

## Findings (38)

| Severity | Finding | Category | Since | Recommendations |
|---|---|---|---|---|
| Critical | [Node n3 does not answer](#observability-2fff52a257) | observability | 2026-10-01T00:00:00Z | 0 |
| Critical | [n2 has 3% of host memory available](#resources-f09a3f0bfe) | resources | 2026-10-01T00:00:00Z | 0 |
| Critical | [SELECT in shop is 7.8x slower than its baseline](#latency-702e15343d) | query | 2026-10-10T23:50:00Z | 0 |
| Critical | [60 slow statements in the last 15 min (4.0/min against 0.01/min before)](#latency-9aea741731) | query | 2026-10-10T23:50:00Z | 0 |
| Critical | [101 lock conflicts per minute on n1](#contention-bc50a2c4c7) | contention | 2026-10-10T23:50:00Z | 0 |
| Critical | [Raft/storage pressure on n2: 1 leader election(s) started; mean heartbeat delay 304 ms; the storage engine stopped writes to the Raft log](#resources-a3f3abab94) | resources | 2026-10-10T23:50:00Z | 0 |
| Critical | [1 idle transaction(s) on n1 hold locks](#contention-0b11dedbfd) | contention | 2026-10-11T00:00:00Z | 0 |
| Critical | [1 idle transaction(s) on n2 hold locks](#contention-ca0f7ce5d3) | contention | 2026-10-11T00:00:00Z | 0 |
| Warning | [Cluster-scope setting default_isolation_level differs between nodes](#configuration-f2c61d153b) | configuration | 2026-10-01T00:00:00Z | 0 |
| Warning | [Automatic ANALYZE is off](#configuration-2c0778179a) | statistics | 2026-10-01T00:00:00Z | 0 |
| Warning | [The data volume of n1 has 9% free](#resources-d5fae715b5) | resources | 2026-10-01T00:00:00Z | 0 |
| Warning | [Load average on n1 is 20.0 on 8 CPUs](#resources-27e33cb98c) | resources | 2026-10-01T00:00:00Z | 0 |
| Warning | [SELECT on orders in shop reads 1,000 rows per row returned](#missing_index-6b74899db0) | index | 2026-10-02T00:00:00Z | 0 |
| Warning | [shop.users (50,000 rows) was never analyzed](#stale_statistics-253d340400) | statistics | 2026-10-02T00:00:00Z | 0 |
| Warning | [10% of UPDATE executions in shop fail with a retryable conflict](#contention-1d6939da4f) | contention | 2026-10-02T00:00:00Z | 0 |
| Warning | [Statement rate in shop is 6.6x its baseline (186/min against 28/min)](#workload_change-5672dd0104) | workload | 2026-10-02T00:00:00Z | 0 |
| Warning | [shop.orders: 289,000 mutations since the last ANALYZE (253% of its rows)](#stale_statistics-f0f8ac4f43) | statistics | 2026-10-04T00:00:00Z | 0 |
| Warning | [Index ix_unused on shop.orders had no reads in 7 days](#unused_index-7ccaaaaf0b) | index | 2026-10-08T00:00:00Z | 0 |
| Warning | [1 restart-class setting(s) changed on n1 since it started](#configuration-0549d0fe6e) | configuration | 2026-10-10T23:30:00Z | 0 |
| Warning | [1 restart-class setting(s) changed on n2 since it started](#configuration-c8304a5496) | configuration | 2026-10-10T23:30:00Z | 0 |
| Warning | [The slow query log on n1 overwrote 15 entries before they were read](#observability-a798554d85) | observability | 2026-10-10T23:50:00Z | 0 |
| Warning | [The slow query log on n2 overwrote 15 entries before they were read](#observability-052ad14f19) | observability | 2026-10-10T23:50:00Z | 0 |
| Warning | [Statement statistics on n1 refused 30 new statement shapes](#observability-1dcfcdeadb) | observability | 2026-10-10T23:50:00Z | 0 |
| Warning | [Statement statistics on n2 refused 30 new statement shapes](#observability-d5bcb3bbfa) | observability | 2026-10-10T23:50:00Z | 0 |
| Warning | [101 lock conflicts per minute on n2](#contention-94e425f011) | contention | 2026-10-10T23:50:00Z | 0 |
| Warning | [18 slow UPDATE statements in shop failed with a lock conflict](#contention-4719d1178f) | contention | 2026-10-10T23:50:00Z | 0 |
| Warning | [15 hash join(s) on n1 ran as nested loops](#resources-226eb70774) | resources | 2026-10-10T23:50:00Z | 0 |
| Warning | [15 hash join(s) on n2 ran as nested loops](#resources-bdc05aa675) | resources | 2026-10-10T23:50:00Z | 0 |
| Warning | [Raft/storage pressure on n1: 1 leader election(s) started; mean heartbeat delay 304 ms](#resources-5677bdbb0d) | resources | 2026-10-10T23:55:00Z | 0 |
| Warning | [1 write statement(s) on n1 running for more than 30 s](#contention-071b3c744c) | contention | 2026-10-11T00:00:00Z | 0 |
| Warning | [1 write statement(s) on n2 running for more than 30 s](#contention-8aed0d9781) | contention | 2026-10-11T00:00:00Z | 0 |
| Warning | [1 partition(s) led by n1 have a follower that does not keep up](#resources-5548ccff8d) | resources | 2026-10-11T00:00:00Z | 0 |
| Info | [engine_metrics_enabled is off on 1 node(s)](#observability-adeb128449) | observability | 2026-10-01T00:00:00Z | 0 |
| Info | [The default isolation level is not serializable](#configuration-ac93e19897) | configuration | 2026-10-01T00:00:00Z | 0 |
| Info | [The slow query log records every statement](#configuration-40b0e28523) | observability | 2026-10-10T23:30:00Z | 0 |
| Info | [1 new statement shape(s) take 75% of the time in shop](#workload_change-79be58b5d7) | workload | 2026-10-10T23:30:00Z | 0 |
| Info | [Write share in shop moved from 21% to 71%](#workload_change-c7104602e8) | workload | 2026-10-10T23:30:00Z | 0 |
| Info | [1 partition(s) wait for a replica set](#resources-716f607749) | resources | 2026-10-11T00:00:00Z | 0 |

<a id="observability-2fff52a257"></a>
### Critical: Node n3 does not answer

`observability-2fff52a257` · observability · status open · seen 17 time(s), last 2026-10-11T00:00:00Z

The collector could not run SHOW DATABASES on n3 at 2026-10-11T00:00:00Z. Nothing on this node is monitored until it answers.

<details><summary>Evidence</summary>

```json
{
  "node": "n3",
  "error": "connection refused",
  "at": "2026-10-11T00:00:00Z"
}
```

</details>

Suggested next steps (detector):

1. Check the process and the HTTP port of the node (GET /health).
1. Check /v1/cluster/health on another node to see whether the cluster still counts this node as a member.

<a id="resources-f09a3f0bfe"></a>
### Critical: n2 has 3% of host memory available

`resources-f09a3f0bfe` · resources · status open · seen 17 time(s), last 2026-10-11T00:00:00Z

Low host memory makes the GC run hard and risks the process being killed. Large sorts and hash joins that do not spill hold their rows in memory.

<details><summary>Evidence</summary>

```json
{
  "node": "n2",
  "host_available_bytes": 400000000,
  "host_total_bytes": 16000000000,
  "process_working_set_bytes": 2000000000
}
```

</details>

Suggested next steps (detector):

1. Check spill_enabled and spill_threshold_rows in SHOW VARIABLES; with spill off, a large sort or hash join holds all its rows in memory.
1. Check the slow-query log for statements with huge rows_read and no spill.

<a id="latency-702e15343d"></a>
### Critical: SELECT in shop is 7.8x slower than its baseline

`latency-702e15343d` · latency · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

Mean 77.5 ms over the last 15 min against 10.0 ms over the 24 h before. The plan changed in the recent window: check statistics freshness and recent index changes first.

<details><summary>Evidence</summary>

```json
{
  "database": "shop",
  "shape_id": "s-slow",
  "kind": "select",
  "sample_sql": "SELECT * FROM users WHERE email = \u0027a@b.com\u0027",
  "recent": {
    "from": "2026-10-10T23:45:00Z",
    "to": "2026-10-11T00:00:00Z",
    "calls": 400,
    "mean_ms": 77.5,
    "stddev_ms": 0,
    "max_ms": 1453500,
    "rows_read": 2000,
    "rows_returned": 400,
    "full_scans": 0,
    "errors": 0,
    "retries": 0,
    "plan_changes": 2
  },
  "baseline": {
    "from": "2026-10-09T23:45:00Z",
    "to": "2026-10-10T23:45:00Z",
    "calls": 29600,
    "mean_ms": 10,
    "stddev_ms": 0,
    "max_ms": 1438000,
    "rows_read": 148000,
    "rows_returned": 29600,
    "full_scans": 0,
    "errors": 0,
    "retries": 0,
    "plan_changes": 0
  },
  "latency_ratio": 7.75,
  "rows_read_per_call_before": 5,
  "rows_read_per_call_now": 5,
  "plan_changed": true
}
```

</details>

Suggested next steps (detector):

1. Open statement_history for the shape to see when the change started, and line it up with variable changes and node restarts (cluster_overview).
1. Compare the current EXPLAIN with what the old plan must have been; check SHOW STATISTICS FOR each table (last_analyzed, stale_mutations).
1. Check the contention and resources findings for the same window before blaming the plan.

<a id="latency-9aea741731"></a>
### Critical: 60 slow statements in the last 15 min (4.0/min against 0.01/min before)

`latency-9aea741731` · latency · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

The slow query log filled faster than its baseline. The top statement by time accounts for 54,000 ms.

<details><summary>Evidence</summary>

```json
{
  "recent_from": "2026-10-10T23:45:00Z",
  "recent_entries": 60,
  "recent_per_minute": 4,
  "baseline_from": "2026-10-09T23:45:00Z",
  "baseline_entries": 12,
  "baseline_per_minute": 0.008,
  "full_scans": 42,
  "spills": 8,
  "failed": 18,
  "top_statements": [
    {
      "database": "shop",
      "count": 42,
      "total_ms": 54000,
      "full_scans": 42,
      "spills": 6,
      "failed": 0,
      "error_codes": [],
      "sample_sql": "SELECT * FROM orders WHERE region = \u0027r44\u0027"
    },
    {
      "database": "shop",
      "count": 18,
      "total_ms": 23130,
      "full_scans": 0,
      "spills": 2,
      "failed": 18,
      "error_codes": [
        "CADB0502"
      ],
      "sample_sql": "UPDATE orders SET note = \u0027x\u0027 WHERE id = 42"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Group the recent entries by statement (slow_queries tool) and check whether one statement or the whole node got slower.
1. One statement: treat it as a query problem (explain_query). All statements: check contention, resources, and Raft health findings.

<a id="contention-bc50a2c4c7"></a>
### Critical: 101 lock conflicts per minute on n1

`contention-bc50a2c4c7` · contention · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

1,520 range-lock/intent conflicts and 40 KV retry waits in the last 15 min. 4 transactions wait at the admission gate and 3 were rejected in the last 15 min: kahuna.max_concurrent_sessions is binding.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "window_from": "2026-10-10T23:45:00Z",
  "range_lock_intent_conflicts": 1520,
  "conflicts_per_minute": 101.3,
  "kv_retry_waits": 40,
  "tx_admission_queued": 4,
  "tx_admission_rejected_queue_full": 3,
  "series": [
    {
      "metric": "kahuna.transactions.range_lock_acquire_intent_conflicts",
      "tags": "",
      "delta_count": 1520
    },
    {
      "metric": "kahuna.kv.retry_waits",
      "tags": "",
      "delta_count": 40
    },
    {
      "metric": "kahuna.tx_admission.queued",
      "tags": "priority=normal",
      "delta_count": 0,
      "first": 0,
      "last": 4
    },
    {
      "metric": "kahuna.tx_admission.rejected_queue_full",
      "tags": "",
      "delta_count": 0,
      "first": 7,
      "last": 10
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Find the statements behind it: contention findings per shape, and failed slow-log entries with CADB0502/CADB0504.
1. The admission gate is a ceiling on concurrent work, not a fix: raise kahuna.max_concurrent_sessions only if the node has CPU headroom (see resources findings). It is a node setting that needs a restart.

<a id="resources-a3f3abab94"></a>
### Critical: Raft/storage pressure on n2: 1 leader election(s) started; mean heartbeat delay 304 ms; the storage engine stopped writes to the Raft log

`resources-a3f3abab94` · resources · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

Over the last 15 min. Leadership churn moves partitions and fails in-flight transactions with retryable codes; refused proposals and a closed backlog gate mean the node cannot absorb its write load.

<details><summary>Evidence</summary>

```json
{
  "node": "n2",
  "window_from": "2026-10-10T23:45:00Z",
  "elections_started": 1,
  "executor_rejections": 0,
  "heartbeat_delay_mean_ms": 304,
  "heartbeat_observations": 1200,
  "backlog_gate_closed": 0,
  "wal_write_stalled": 1,
  "wal_delayed_write_rate_bytes_per_second": 0,
  "series": [
    {
      "metric": "raft.elections_started_total",
      "tags": "",
      "delta_count": 1
    },
    {
      "metric": "raft.heartbeat_delay_ms",
      "tags": "",
      "delta_count": 1200
    },
    {
      "metric": "raft.wal.write_stalled",
      "tags": "",
      "delta_count": 0,
      "last": 1
    },
    {
      "metric": "raft.wal.delayed_write_rate",
      "tags": "",
      "delta_count": 0,
      "last": 0
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Check the node's CPU and disk findings first: heartbeat delay is usually CPU starvation; a closed backlog gate or a stalled Raft log is usually disk throughput.
1. Compare with other nodes: one slow node points at its host; all nodes point at the workload.
1. Read SHOW ENGINE STATS LIKE 'raft.executor%' twice a minute apart to separate a periodic stall from sustained pressure (docs/engine-stats.md).

<a id="contention-0b11dedbfd"></a>
### Critical: 1 idle transaction(s) on n1 hold locks

`contention-0b11dedbfd` · contention · status open · seen 1 time(s), last 2026-10-11T00:00:00Z

The oldest is open for 700 s. Together they wrote 3 keys, and no other transaction can write those rows until they end.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "at": "2026-10-11T00:00:00Z",
  "idle_transactions": 1,
  "oldest_age_seconds": 700,
  "modified_keys": 3,
  "threshold_idle_seconds": 30,
  "transaction_idle_timeout_ms": "300000",
  "transactions": [
    {
      "transaction_id": "n1-t1.0",
      "database": "shop",
      "user": "app",
      "client_address": "10.0.0.7",
      "isolation": "Serializable",
      "locking": "Pessimistic",
      "age_ms": 700000,
      "idle_ms": 45000,
      "modified_keys": 3,
      "holds_ddl_lock": false,
      "last_sql": "UPDATE orders SET note = \u0027x\u0027 WHERE id = 1"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Confirm that the transaction is still open: SHOW CLUSTER TRANSACTIONS.
1. Find the client from user, client_address and last_sql. The usual cause is a code path that returns or throws without COMMIT or ROLLBACK, or a slow external call inside the transaction.
1. Recommend KILL TRANSACTION '<transaction_id>' only as an action for the operator: it rolls back the client's work, and the client's next statement fails with CADB0565.
1. Recommend the fix in the application. A lower transaction_idle_timeout_ms limits the damage, but it does not remove the cause.

<a id="contention-ca0f7ce5d3"></a>
### Critical: 1 idle transaction(s) on n2 hold locks

`contention-ca0f7ce5d3` · contention · status open · seen 1 time(s), last 2026-10-11T00:00:00Z

The oldest is open for 700 s. Together they wrote 3 keys, and no other transaction can write those rows until they end.

<details><summary>Evidence</summary>

```json
{
  "node": "n2",
  "at": "2026-10-11T00:00:00Z",
  "idle_transactions": 1,
  "oldest_age_seconds": 700,
  "modified_keys": 3,
  "threshold_idle_seconds": 30,
  "transaction_idle_timeout_ms": "300000",
  "transactions": [
    {
      "transaction_id": "n2-t1.0",
      "database": "shop",
      "user": "app",
      "client_address": "10.0.0.7",
      "isolation": "Serializable",
      "locking": "Pessimistic",
      "age_ms": 700000,
      "idle_ms": 45000,
      "modified_keys": 3,
      "holds_ddl_lock": false,
      "last_sql": "UPDATE orders SET note = \u0027x\u0027 WHERE id = 1"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Confirm that the transaction is still open: SHOW CLUSTER TRANSACTIONS.
1. Find the client from user, client_address and last_sql. The usual cause is a code path that returns or throws without COMMIT or ROLLBACK, or a slow external call inside the transaction.
1. Recommend KILL TRANSACTION '<transaction_id>' only as an action for the operator: it rolls back the client's work, and the client's next statement fails with CADB0565.
1. Recommend the fix in the application. A lower transaction_idle_timeout_ms limits the damage, but it does not remove the cause.

<a id="configuration-f2c61d153b"></a>
### Warning: Cluster-scope setting default_isolation_level differs between nodes

`configuration-f2c61d153b` · configuration · status open · seen 17 time(s), last 2026-10-11T00:00:00Z

2 different values across 2 nodes. CamusDB requires the fleet to agree on cluster-scope settings; a statement can behave differently depending on the node that serves it.

<details><summary>Evidence</summary>

```json
{
  "setting": "default_isolation_level",
  "values": {
    "serializable": [
      {
        "node": "n1",
        "source": "default"
      }
    ],
    "read committed": [
      {
        "node": "n2",
        "source": "config"
      }
    ]
  },
  "mutability": "runtime"
}
```

</details>

Suggested next steps (detector):

1. Read the 'source' of each value: a 'config' or 'env' source on one node means a local file or environment differs from the rest.
1. Align with SET CLUSTER SETTING default_isolation_level = <value>; and remove the local override, or fix config.yml on the odd node.

<a id="configuration-2c0778179a"></a>
### Warning: Automatic ANALYZE is off

`configuration-2c0778179a` · configuration · status open · seen 17 time(s), last 2026-10-11T00:00:00Z

Statistics refresh only when someone runs ANALYZE by hand. As tables change, the optimizer prices plans from data that no longer exists, which shows up later as plan regressions and missed indexes.

<details><summary>Evidence</summary>

```json
{
  "setting": "auto_analyze_enabled",
  "nodes": [
    {
      "node": "n1",
      "value": "false",
      "default": "true",
      "source": "cluster"
    },
    {
      "node": "n2",
      "value": "false",
      "default": "true",
      "source": "cluster"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. SET CLUSTER SETTING auto_analyze_enabled = true; (the job is throttled and lock-free), or schedule ANALYZE for the tables that change.

<a id="resources-d5fae715b5"></a>
### Warning: The data volume of n1 has 9% free

`resources-d5fae715b5` · resources · status open · seen 17 time(s), last 2026-10-11T00:00:00Z

Below min_free_disk_bytes the node refuses writes with CADB0536. Free space also has to cover the compaction of the storage engine, which needs extra room for a time.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "total_bytes": 1000000000,
  "available_bytes": 90000000,
  "free_fraction": 0.09,
  "below_watermark": false,
  "threshold": 0.15
}
```

</details>

Suggested next steps (detector):

1. Check SHOW ORPHAN TABLES / SHOW ORPHAN DATABASES: dropped objects keep their data until the retention window ends.
1. Check MVCC history retention and old branches (SHOW BRANCHES FROM <db>) that pin old revisions.
1. Grow the volume before it fills; do not delete files under the data directory by hand.

<a id="resources-27e33cb98c"></a>
### Warning: Load average on n1 is 20.0 on 8 CPUs

`resources-27e33cb98c` · resources · status open · seen 17 time(s), last 2026-10-11T00:00:00Z

The run queue is more than twice the CPU count. Raft heartbeats and commits compete with query work, which raises latency for every statement.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "load_average_1m": 20,
  "processors": 8,
  "process_cpu_percent": 42.5
}
```

</details>

Suggested next steps (detector):

1. Find the expensive statements of the window (top_statements by total time) before adding capacity.

<a id="missing_index-6b74899db0"></a>
### Warning: SELECT on orders in shop reads 1,000 rows per row returned

`missing_index-6b74899db0` · missing_index · status open · seen 16 time(s), last 2026-10-11T00:00:00Z

240 executions in the last 60 min, mean 50.0 ms, 100% full scans, 3.7% of the statement time in the window. Candidate: region.

<details><summary>Evidence</summary>

```json
{
  "source": "statement_stats",
  "window_from": "2026-10-10T23:00:00Z",
  "window_to": "2026-10-11T00:00:00Z",
  "database": "shop",
  "kind": "select",
  "sample_sql": "SELECT * FROM orders WHERE region = \u0027emea\u0027",
  "calls": 240,
  "mean_ms": 50,
  "total_ms": 12000,
  "share_of_time": 0.0373,
  "rows_read": 2400000,
  "rows_returned": 2400,
  "read_amplification": 1000,
  "full_scan_share": 1,
  "plan": "sort  id  est_rows=5\nfilter  region = \u0027emea\u0027  est_rows=5\ntable-scan  table=orders  est_rows=100000",
  "full_scan_tables": [
    "orders"
  ],
  "residual_filters": [
    "region = \u0027emea\u0027"
  ],
  "candidate_indexes": [
    {
      "table": "orders",
      "columns": [
        "region"
      ],
      "create": "CREATE INDEX dba_orders_region ON orders (region)"
    }
  ],
  "thresholds": {
    "min_calls": 10,
    "read_amplification": 20,
    "full_scan_share": 0.5,
    "min_mean_ms": 20
  }
}
```

</details>

Suggested next steps (detector):

1. Read the plan with explain_query and confirm the full scan and the residual filter.
1. Check the table's existing indexes (run_diagnostic_query: SHOW INDEXES FROM) — an index may exist that the planner does not choose, which points at statistics, not at a missing index.
1. Prove the candidate on a branch: whatif_index with "CREATE INDEX dba_orders_region ON orders (region)". Compare rows_read and actual_time_ms before and after.
1. Consider the write cost: every index adds one KV write per row mutation of the table. Check the table's write rate in statement statistics.

<a id="stale_statistics-253d340400"></a>
### Warning: shop.users (50,000 rows) was never analyzed

`stale_statistics-253d340400` · stale_statistics · status open · seen 16 time(s), last 2026-10-11T00:00:00Z

The optimizer prices every predicate on this table with fallback selectivities, so it may prefer a full scan over a good index, or pick the wrong join order. auto_analyze_enabled is false, so only a manual ANALYZE refreshes it.

<details><summary>Evidence</summary>

```json
{
  "database": "shop",
  "table": "users",
  "estimated_rows": 50000,
  "stale_mutations": 0,
  "stale_fraction": 0,
  "stale_observed_since": "2026-10-10T04:00:00Z",
  "estimated_rows_at_that_time": 50000,
  "read_at": "2026-10-11T00:00:00Z",
  "auto_analyze": {
    "auto_analyze_enabled": "false",
    "auto_analyze_fraction_stale_rows": "0.2",
    "auto_analyze_min_stale_rows": null,
    "auto_analyze_check_interval_ms": null,
    "auto_analyze_load_pause_threshold": null,
    "auto_analyze_max_rows_per_second": null
  },
  "note": "SHOW STATISTICS answers from one node\u0027s cache; another node may hold older statistics until it reloads."
}
```

</details>

Suggested next steps (detector):

1. Recommend ANALYZE users; it publishes atomically and is safe online, but it reads the whole table.
1. Check the table's options in SHOW CREATE TABLE for sql_stats_automatic_collection_enabled = false.
1. Look for latency or missing-index findings on statements over this table; stale statistics are often their cause.

<a id="contention-1d6939da4f"></a>
### Warning: 10% of UPDATE executions in shop fail with a retryable conflict

`contention-1d6939da4f` · contention · status open · seen 16 time(s), last 2026-10-11T00:00:00Z

8 retryable failures in 80 executions over the last 15 min. Each one is work the client repeats from BEGIN.

<details><summary>Evidence</summary>

```json
{
  "database": "shop",
  "shape_id": "s-upd",
  "kind": "update",
  "sample_sql": "UPDATE orders SET note = \u0027x\u0027 WHERE id = 7",
  "window_from": "2026-10-10T23:45:00Z",
  "calls": 80,
  "errors": 8,
  "retries": 8,
  "retry_share": 0.1,
  "mean_ms": 8,
  "rows_read": 80,
  "full_scans": 0
}
```

</details>

Suggested next steps (detector):

1. Find the hot key: look for a counter row, a sequence-like column, or a 'latest' row that every transaction updates.
1. Check whether the transactions are long (several statements, or a client round trip inside the transaction): SHOW CLUSTER TRANSACTIONS lists them with age_ms, idle_ms and modified_keys.
1. Consider SET TRANSACTION LOCKING OPTIMISTIC for read-mostly transactions, or READ COMMITTED where serializability is not needed — both are behavior changes the application owner must approve.

<a id="workload_change-5672dd0104"></a>
### Warning: Statement rate in shop is 6.6x its baseline (186/min against 28/min)

`workload_change-5672dd0104` · workload_change · status open · seen 16 time(s), last 2026-10-11T00:00:00Z

The database receives much more work than in the baseline. Check whether the indexes, the admission settings and the node capacity were sized for it.

<details><summary>Evidence</summary>

```json
{
  "database": "shop",
  "recent_from": "2026-10-10T23:00:00Z",
  "baseline_from": "2026-10-09T23:00:00Z",
  "recent_calls_per_minute": 186,
  "baseline_calls_per_minute": 28,
  "ratio": 6.64,
  "biggest_movers": [
    {
      "shape_id": "s-slow",
      "kind": "select",
      "sample_sql": "SELECT * FROM users WHERE email = \u0027a@b.com\u0027",
      "recent_calls": 2400,
      "baseline_calls": 28800
    },
    {
      "shape_id": "s-upd",
      "kind": "update",
      "sample_sql": "UPDATE orders SET note = \u0027x\u0027 WHERE id = 7",
      "recent_calls": 480,
      "baseline_calls": 5760
    },
    {
      "shape_id": "s-ins",
      "kind": "insert",
      "sample_sql": "INSERT INTO orders (id, note) VALUES (1, \u0027x\u0027)",
      "recent_calls": 7440,
      "baseline_calls": 2880
    },
    {
      "shape_id": "s-scan",
      "kind": "select",
      "sample_sql": "SELECT * FROM orders WHERE region = \u0027emea\u0027",
      "recent_calls": 240,
      "baseline_calls": 2880
    },
    {
      "shape_id": "s-new",
      "kind": "select",
      "sample_sql": "SELECT count(*) FROM orders GROUP BY region",
      "recent_calls": 600,
      "baseline_calls": 0
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Ask whether a deploy, a batch job or a traffic event explains the change.
1. Check resources and contention findings for the same window.

<a id="stale_statistics-f0f8ac4f43"></a>
### Warning: shop.orders: 289,000 mutations since the last ANALYZE (253% of its rows)

`stale_statistics-f0f8ac4f43` · stale_statistics · status open · seen 14 time(s), last 2026-10-11T00:00:00Z

The histograms and distinct counts describe the table as it was at 2026-09-30T00:00:00Z. auto_analyze_enabled is false, so only a manual ANALYZE refreshes it.

<details><summary>Evidence</summary>

```json
{
  "database": "shop",
  "table": "orders",
  "estimated_rows": 114400,
  "last_analyzed": "2026-09-30T00:00:00Z",
  "stale_mutations": 289000,
  "stale_fraction": 2.526,
  "stale_observed_since": "2026-10-10T04:00:00Z",
  "estimated_rows_at_that_time": 113200,
  "read_at": "2026-10-11T00:00:00Z",
  "auto_analyze": {
    "auto_analyze_enabled": "false",
    "auto_analyze_fraction_stale_rows": "0.2",
    "auto_analyze_min_stale_rows": null,
    "auto_analyze_check_interval_ms": null,
    "auto_analyze_load_pause_threshold": null,
    "auto_analyze_max_rows_per_second": null
  },
  "note": "SHOW STATISTICS answers from one node\u0027s cache; another node may hold older statistics until it reloads."
}
```

</details>

Suggested next steps (detector):

1. Recommend ANALYZE orders; it publishes atomically and is safe online, but it reads the whole table.
1. Check the table's options in SHOW CREATE TABLE for sql_stats_automatic_collection_enabled = false.
1. Look for latency or missing-index findings on statements over this table; stale statistics are often their cause.

<a id="unused_index-7ccaaaaf0b"></a>
### Warning: Index ix_unused on shop.orders had no reads in 7 days

`unused_index-7ccaaaaf0b` · unused_index · status open · seen 10 time(s), last 2026-10-11T00:00:00Z

No statement read the index on any of 2 node(s) since 2026-10-04T00:00:00Z, while DML wrote 60,690 index entries. It costs a KV write per row change and gives nothing back in this window.

<details><summary>Evidence</summary>

```json
{
  "database": "shop",
  "table": "orders",
  "index": "ix_unused",
  "window_from": "2026-10-04T00:00:00Z",
  "window_to": "2026-10-11T00:00:00Z",
  "observed_since": "2026-10-01T00:00:00Z",
  "nodes_reporting": 2,
  "reads": 0,
  "constraint_reads": 0,
  "index_entries_written": 60690,
  "counter_resets_in_window": 1,
  "node_restarts_in_window": 1,
  "table_estimated_rows": 114400,
  "table_indexes": [
    "~pk",
    "ix_unused",
    "ix_used"
  ]
}
```

</details>

Suggested next steps (detector):

1. Read SHOW CREATE TABLE orders: if a FOREIGN KEY names the index's columns, the index can serve the constraint — keep it. The server refuses to drop an index that a foreign key needs.
1. Search the application for jobs that run less often than the window (monthly reports, year-end closes, admin screens).
1. Check whether another index has the same leading columns; a redundant prefix index is the safest one to drop.
1. If it is unused, recommend DROP INDEX ix_unused ON orders. The rollback is a CREATE INDEX with the key list from the Key column of SHOW INDEXES FROM orders, and with its Include list.

<a id="configuration-0549d0fe6e"></a>
### Warning: 1 restart-class setting(s) changed on n1 since it started

`configuration-0549d0fe6e` · configuration · status open · seen 7 time(s), last 2026-10-11T00:00:00Z

SHOW VARIABLES reports the new values, but the component that reads them latched the old ones at startup. The node behaves as configured only after a restart.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "node_started": "2026-09-27T12:40:00Z",
  "settings": [
    {
      "name": "statement_stats_max_shapes",
      "old_value": "1000",
      "new_value": "2000",
      "changed_at": "2026-10-10T04:00:00Z"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Plan a rolling restart of the node, or revert the change with RESET CLUSTER SETTING if it was a mistake.

<a id="configuration-c8304a5496"></a>
### Warning: 1 restart-class setting(s) changed on n2 since it started

`configuration-c8304a5496` · configuration · status open · seen 7 time(s), last 2026-10-11T00:00:00Z

SHOW VARIABLES reports the new values, but the component that reads them latched the old ones at startup. The node behaves as configured only after a restart.

<details><summary>Evidence</summary>

```json
{
  "node": "n2",
  "node_started": "2026-10-05T03:50:00Z",
  "settings": [
    {
      "name": "statement_stats_max_shapes",
      "old_value": "1000",
      "new_value": "2000",
      "changed_at": "2026-10-10T04:00:00Z"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Plan a rolling restart of the node, or revert the change with RESET CLUSTER SETTING if it was a mistake.

<a id="observability-a798554d85"></a>
### Warning: The slow query log on n1 overwrote 15 entries before they were read

`observability-a798554d85` · observability · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

The ring holds 10 entries and the threshold is 0 ms. Statements over the threshold arrive faster than one collection interval drains them, so the slow-query evidence for this node is a sample, not a full record.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "lost_entries": 15,
  "window_from": "2026-10-10T23:00:00Z",
  "slow_query_log_threshold_ms": "0",
  "slow_query_log_max_entries": "10"
}
```

</details>

Suggested next steps (detector):

1. Raise slow_query_log_threshold_ms (runtime) so only genuinely slow statements qualify.
1. Or raise slow_query_log_max_entries (restart-class), or shorten collect_interval_seconds.

<a id="observability-052ad14f19"></a>
### Warning: The slow query log on n2 overwrote 15 entries before they were read

`observability-052ad14f19` · observability · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

The ring holds 10 entries and the threshold is 0 ms. Statements over the threshold arrive faster than one collection interval drains them, so the slow-query evidence for this node is a sample, not a full record.

<details><summary>Evidence</summary>

```json
{
  "node": "n2",
  "lost_entries": 15,
  "window_from": "2026-10-10T23:00:00Z",
  "slow_query_log_threshold_ms": "0",
  "slow_query_log_max_entries": "10"
}
```

</details>

Suggested next steps (detector):

1. Raise slow_query_log_threshold_ms (runtime) so only genuinely slow statements qualify.
1. Or raise slow_query_log_max_entries (restart-class), or shorten collect_interval_seconds.

<a id="observability-1dcfcdeadb"></a>
### Warning: Statement statistics on n1 refused 30 new statement shapes

`observability-1dcfcdeadb` · observability · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

The table holds 2000 shapes and is full. Statements with a new shape are not counted, so the missing-index, latency and workload detectors cannot see them on this node.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "window_from": "2026-10-10T23:00:00Z",
  "shapes_refused": 30,
  "statement_stats_max_shapes": "2000"
}
```

</details>

Suggested next steps (detector):

1. Raise statement_stats_max_shapes (restart-class) in config.yml and restart the node.
1. Check whether the application builds SQL text with inlined values that vary in structure (for example IN lists of many sizes), which creates a new shape per variant.

<a id="observability-d5bcb3bbfa"></a>
### Warning: Statement statistics on n2 refused 30 new statement shapes

`observability-d5bcb3bbfa` · observability · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

The table holds 2000 shapes and is full. Statements with a new shape are not counted, so the missing-index, latency and workload detectors cannot see them on this node.

<details><summary>Evidence</summary>

```json
{
  "node": "n2",
  "window_from": "2026-10-10T23:00:00Z",
  "shapes_refused": 30,
  "statement_stats_max_shapes": "2000"
}
```

</details>

Suggested next steps (detector):

1. Raise statement_stats_max_shapes (restart-class) in config.yml and restart the node.
1. Check whether the application builds SQL text with inlined values that vary in structure (for example IN lists of many sizes), which creates a new shape per variant.

<a id="contention-94e425f011"></a>
### Warning: 101 lock conflicts per minute on n2

`contention-94e425f011` · contention · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

1,520 range-lock/intent conflicts and 40 KV retry waits in the last 15 min. 4 transactions wait at the admission gate and 0 were rejected in the last 15 min: kahuna.max_concurrent_sessions is binding.

<details><summary>Evidence</summary>

```json
{
  "node": "n2",
  "window_from": "2026-10-10T23:45:00Z",
  "range_lock_intent_conflicts": 1520,
  "conflicts_per_minute": 101.3,
  "kv_retry_waits": 40,
  "tx_admission_queued": 4,
  "tx_admission_rejected_queue_full": 0,
  "series": [
    {
      "metric": "kahuna.transactions.range_lock_acquire_intent_conflicts",
      "tags": "",
      "delta_count": 1520
    },
    {
      "metric": "kahuna.kv.retry_waits",
      "tags": "",
      "delta_count": 40
    },
    {
      "metric": "kahuna.tx_admission.queued",
      "tags": "priority=normal",
      "delta_count": 0,
      "first": 0,
      "last": 4
    },
    {
      "metric": "kahuna.tx_admission.rejected_queue_full",
      "tags": "",
      "delta_count": 0,
      "first": 0,
      "last": 0
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Find the statements behind it: contention findings per shape, and failed slow-log entries with CADB0502/CADB0504.
1. The admission gate is a ceiling on concurrent work, not a fix: raise kahuna.max_concurrent_sessions only if the node has CPU headroom (see resources findings). It is a node setting that needs a restart.

<a id="contention-4719d1178f"></a>
### Warning: 18 slow UPDATE statements in shop failed with a lock conflict

`contention-4719d1178f` · contention · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

Each waited up to the lock deadline before it failed (CADB0502). A slow failure is a statement that blocked, then lost.

<details><summary>Evidence</summary>

```json
{
  "database": "shop",
  "fingerprint": "861fbd7f5b1d6e76",
  "sample_sql": "UPDATE orders SET note = \u0027x\u0027 WHERE id = 42",
  "failures": 18,
  "error_codes": {
    "CADB0502": 18
  },
  "mean_duration_ms": 1285,
  "window_from": "2026-10-10T23:45:00Z"
}
```

</details>

Suggested next steps (detector):

1. Compare lock_wait_deadline_ms (SHOW VARIABLES) with the durations: failures at the deadline mean the holder runs longer than the deadline.
1. Find the holder: long-running writes in SHOW CLUSTER QUERIES, or explicit transactions that are idle between statements in SHOW CLUSTER TRANSACTIONS (state idle, modified_keys above 0).

<a id="resources-226eb70774"></a>
### Warning: 15 hash join(s) on n1 ran as nested loops

`resources-226eb70774` · resources · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

In the last 15 min, the build side of these joins passed its memory limit with spilling off. A nested loop takes time in proportion to the product of the two sides.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "window_from": "2026-10-10T23:45:00Z",
  "window_to": "2026-10-11T00:00:00Z",
  "nested_loop_fallbacks": 15,
  "spill_enabled": "false"
}
```

</details>

Suggested next steps (detector):

1. Read spill_enabled with the settings tool. With spilling on, a large build goes to disk and the join stays a hash join.
1. Find the statement: slow_queries grouped, for joins with a high rows_read. EXPLAIN (ANALYZE) on a branch shows ran=nested-loop-fallback.

<a id="resources-bdc05aa675"></a>
### Warning: 15 hash join(s) on n2 ran as nested loops

`resources-bdc05aa675` · resources · status open · seen 3 time(s), last 2026-10-11T00:00:00Z

In the last 15 min, the build side of these joins passed its memory limit with spilling off. A nested loop takes time in proportion to the product of the two sides.

<details><summary>Evidence</summary>

```json
{
  "node": "n2",
  "window_from": "2026-10-10T23:45:00Z",
  "window_to": "2026-10-11T00:00:00Z",
  "nested_loop_fallbacks": 15,
  "spill_enabled": "false"
}
```

</details>

Suggested next steps (detector):

1. Read spill_enabled with the settings tool. With spilling on, a large build goes to disk and the join stays a hash join.
1. Find the statement: slow_queries grouped, for joins with a high rows_read. EXPLAIN (ANALYZE) on a branch shows ran=nested-loop-fallback.

<a id="resources-5677bdbb0d"></a>
### Warning: Raft/storage pressure on n1: 1 leader election(s) started; mean heartbeat delay 304 ms

`resources-5677bdbb0d` · resources · status open · seen 2 time(s), last 2026-10-11T00:00:00Z

Over the last 15 min. Leadership churn moves partitions and fails in-flight transactions with retryable codes; refused proposals and a closed backlog gate mean the node cannot absorb its write load.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "window_from": "2026-10-10T23:45:00Z",
  "elections_started": 1,
  "executor_rejections": 0,
  "heartbeat_delay_mean_ms": 304,
  "heartbeat_observations": 1200,
  "backlog_gate_closed": 0,
  "wal_write_stalled": 0,
  "wal_delayed_write_rate_bytes_per_second": 0,
  "series": [
    {
      "metric": "raft.elections_started_total",
      "tags": "",
      "delta_count": 1
    },
    {
      "metric": "raft.heartbeat_delay_ms",
      "tags": "",
      "delta_count": 1200
    },
    {
      "metric": "raft.wal.write_stalled",
      "tags": "",
      "delta_count": 0,
      "last": 0
    },
    {
      "metric": "raft.wal.delayed_write_rate",
      "tags": "",
      "delta_count": 0,
      "last": 0
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Check the node's CPU and disk findings first: heartbeat delay is usually CPU starvation; a closed backlog gate or a stalled Raft log is usually disk throughput.
1. Compare with other nodes: one slow node points at its host; all nodes point at the workload.
1. Read SHOW ENGINE STATS LIKE 'raft.executor%' twice a minute apart to separate a periodic stall from sustained pressure (docs/engine-stats.md).

<a id="contention-071b3c744c"></a>
### Warning: 1 write statement(s) on n1 running for more than 30 s

`contention-071b3c744c` · contention · status open · seen 1 time(s), last 2026-10-11T00:00:00Z

A write holds its locks until it commits or rolls back, and CANCEL QUERY cannot stop a write. Every other writer on the same rows or ranges waits or retries meanwhile. KILL TRANSACTION rolls back an explicit transaction at its next batch of writes; it does not apply to an autocommit statement.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "at": "2026-10-11T00:00:00Z",
  "statements": [
    {
      "query_id": "q1",
      "database": "shop",
      "kind": "update",
      "elapsed_ms": 95000,
      "sql": "UPDATE orders SET note = \u0027x\u0027"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Check whether the write is a bulk operation that should run in batches (DELETE … WHERE … LIMIT n in a loop, or row-level TTL for expiry).
1. Check its plan: a full-scan UPDATE or DELETE locks the whole table range.
1. Check SHOW TRIGGERS ON the table: a trigger runs once per row, inside the statement.

<a id="contention-8aed0d9781"></a>
### Warning: 1 write statement(s) on n2 running for more than 30 s

`contention-8aed0d9781` · contention · status open · seen 1 time(s), last 2026-10-11T00:00:00Z

A write holds its locks until it commits or rolls back, and CANCEL QUERY cannot stop a write. Every other writer on the same rows or ranges waits or retries meanwhile. KILL TRANSACTION rolls back an explicit transaction at its next batch of writes; it does not apply to an autocommit statement.

<details><summary>Evidence</summary>

```json
{
  "node": "n2",
  "at": "2026-10-11T00:00:00Z",
  "statements": [
    {
      "query_id": "q1",
      "database": "shop",
      "kind": "update",
      "elapsed_ms": 95000,
      "sql": "UPDATE orders SET note = \u0027x\u0027"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Check whether the write is a bulk operation that should run in batches (DELETE … WHERE … LIMIT n in a loop, or row-level TTL for expiry).
1. Check its plan: a full-scan UPDATE or DELETE locks the whole table range.
1. Check SHOW TRIGGERS ON the table: a trigger runs once per row, inside the statement.

<a id="resources-5548ccff8d"></a>
### Warning: 1 partition(s) led by n1 have a follower that does not keep up

`resources-5548ccff8d` · resources · status open · seen 1 time(s), last 2026-10-11T00:00:00Z

The largest lag is 25,000 committed entries, and 1 partition(s) have a follower whose disk stalls. Until the follower catches up, the partition tolerates fewer failures than its replica count says.

<details><summary>Evidence</summary>

```json
{
  "node": "n1",
  "at": "2026-10-11T00:00:00Z",
  "partitions_behind": 1,
  "partitions_with_stalled_followers": 1,
  "max_follower_lag": 25000,
  "threshold_lag_entries": 10000,
  "partitions": [
    {
      "partition_id": 1,
      "kind": "data",
      "state": "active",
      "leader": "n1",
      "leader_is_local": true,
      "awaiting_placement": false,
      "log_ops_per_sec": 12.5,
      "wal_queue_depth": 3,
      "commit_wait_ms": 0.8,
      "max_follower_lag": 25000,
      "stalled_followers": 1
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Take a second reading with collect_now: a follower that restarted reports a large lag for a short time.
1. Find the slow follower: compare the disk, CPU and Raft findings of the other nodes. One slow node points at its host.
1. SHOW PARTITIONS on the leader gives voters and learners. SHOW RANGES FROM TABLE t maps a table to its partitions.

<a id="observability-adeb128449"></a>
### Info: engine_metrics_enabled is off on 1 node(s)

`observability-adeb128449` · observability · status open · seen 17 time(s), last 2026-10-11T00:00:00Z

Without engine_metrics_enabled, the agent cannot see engine metrics: contention and Raft health detection.

<details><summary>Evidence</summary>

```json
{
  "setting": "engine_metrics_enabled",
  "nodes": [
    "n2"
  ],
  "mutability": "restart",
  "scope": "node"
}
```

</details>

Suggested next steps (detector):

1. Set engine_metrics_enabled: true in config.yml and restart the node (the setting is restart-class).

<a id="configuration-ac93e19897"></a>
### Info: The default isolation level is not serializable

`configuration-ac93e19897` · configuration · status open · seen 17 time(s), last 2026-10-11T00:00:00Z

Transactions that do not state an isolation level run with weaker guarantees than CamusDB's default. That trades anomalies for fewer conflicts; the application owner must know it.

<details><summary>Evidence</summary>

```json
{
  "setting": "default_isolation_level",
  "nodes": [
    {
      "node": "n2",
      "value": "read committed",
      "default": "serializable",
      "source": "config"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Confirm with the application owner that read committed is intended for every transaction that does not set its own level.

<a id="configuration-40b0e28523"></a>
### Info: The slow query log records every statement

`configuration-40b0e28523` · configuration · status open · seen 7 time(s), last 2026-10-11T00:00:00Z

A threshold of 0 records fast statements too. On a busy node the ring turns over in seconds and evicts the slow statement the log exists to keep.

<details><summary>Evidence</summary>

```json
{
  "setting": "slow_query_log_threshold_ms",
  "nodes": [
    {
      "node": "n1",
      "value": "0",
      "default": "1000",
      "source": "cluster"
    },
    {
      "node": "n2",
      "value": "0",
      "default": "1000",
      "source": "cluster"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. SET CLUSTER SETTING slow_query_log_threshold_ms = 1000; (runtime) unless a reproduction on an idle node needs 0.

<a id="workload_change-79be58b5d7"></a>
### Info: 1 new statement shape(s) take 75% of the time in shop

`workload_change-79be58b5d7` · workload_change · status open · seen 7 time(s), last 2026-10-11T00:00:00Z

Statements never seen in the baseline now take a large share of the database's time. New statements arrive without index review; check them first.

<details><summary>Evidence</summary>

```json
{
  "database": "shop",
  "recent_from": "2026-10-10T23:00:00Z",
  "share_of_time": 0.746,
  "shapes": [
    {
      "shape_id": "s-new",
      "kind": "select",
      "sample_sql": "SELECT count(*) FROM orders GROUP BY region",
      "calls": 600,
      "mean_ms": 400,
      "full_scan_share": 0,
      "read_amplification": 2,
      "first_seen": "2026-10-10T23:05:00Z"
    }
  ]
}
```

</details>

Suggested next steps (detector):

1. Run explain_query on each new shape with a full-scan share above 0.
1. Find the deploy that introduced them; the application owner can confirm the expected rate.

<a id="workload_change-c7104602e8"></a>
### Info: Write share in shop moved from 21% to 71%

`workload_change-c7104602e8` · workload_change · status open · seen 7 time(s), last 2026-10-11T00:00:00Z

The balance between reads and writes changed. More writes raise the cost of every index and the chance of lock conflicts; fewer writes make more indexes affordable.

<details><summary>Evidence</summary>

```json
{
  "database": "shop",
  "recent_from": "2026-10-10T23:00:00Z",
  "recent_write_share": 0.71,
  "baseline_write_share": 0.214
}
```

</details>

Suggested next steps (detector):

1. Re-check unused_index findings and contention findings in the light of the new mix.

<a id="resources-716f607749"></a>
### Info: 1 partition(s) wait for a replica set

`resources-716f607749` · resources · status open · seen 1 time(s), last 2026-10-11T00:00:00Z

The replication factor asks for a replica set that the partitions do not have yet. Every voter hosts them until the placement pass assigns one, so they cost more disk and more replication traffic than configured.

<details><summary>Evidence</summary>

```json
{
  "reported_by": "n1",
  "at": "2026-10-11T00:00:00Z",
  "partitions_awaiting_placement": 1,
  "partition_ids": [
    2
  ]
}
```

</details>

Suggested next steps (detector):

1. A new partition waits for a short time, and that is normal. If the finding stays open, check that enough nodes are members for the replication factor (GET /v1/cluster/placement).
