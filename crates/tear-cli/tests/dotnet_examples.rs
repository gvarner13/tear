#![cfg(unix)]
//! The .NET example, a real ASP.NET Core API, run by `tear test` as a user runs it: each planted
//! bug is found, shrunk and replayed, and the fixed API passes.
//!
//! `dotnet build` runs once per test binary. Set `TEAR_SKIP_DOTNET_HOST=1` to skip the file; a
//! missing `dotnet`, and a restore that can't run (a cold NuGet cache with no network), also skip
//! with the reason. A build that fails is a failure.

mod support;

use serde_json::{json, Value};
use std::process::Command;
use std::sync::OnceLock;
use support::{dotnet_ready, repo_root, tear_bin};

fn built() -> bool {
    static BUILT: OnceLock<bool> = OnceLock::new();
    *BUILT.get_or_init(|| dotnet_ready(&repo_root().join("examples/orders-dotnet/tear")))
}

/// `tear --json test --host 'dotnet …' <args…>`: the exit code and the report.
fn tear_test(args: &[&str]) -> (i32, Value) {
    let out = Command::new(tear_bin())
        .args(["--json", "test", "--host"])
        .arg("dotnet examples/orders-dotnet/tear/bin/Debug/net10.0/OrdersApi.Tear.dll")
        .args(args)
        .current_dir(repo_root())
        .output()
        .expect("run tear test");
    let stdout = String::from_utf8_lossy(&out.stdout);
    let report = serde_json::from_str(&stdout)
        .unwrap_or_else(|e| panic!("{e}: {stdout}\n{}", String::from_utf8_lossy(&out.stderr)));
    (out.status.code().unwrap_or(-1), report)
}

fn steps(report: &Value) -> Vec<Value> {
    report["failure"]["steps"]
        .as_array()
        .expect("failure steps")
        .iter()
        .map(|step| step["step"].clone())
        .collect()
}

fn assert_replays(bug: &[&str], report: &Value) {
    let token = report["failure"]["replayToken"].as_str().expect("a token");
    for _ in 0..3 {
        let (code, replayed) = tear_test(&[bug, &["--replay", token]].concat());
        assert_eq!(code, 1, "the replay passed: {replayed}");
        assert_eq!(replayed["reproducedFailure"], true, "{replayed}");
        assert_eq!(
            replayed["failure"]["origin"], report["failure"]["origin"],
            "{replayed}"
        );
    }
}

fn order() -> Value {
    json!({ "api": { "method": "POST", "path": "/orders", "body": { "quantity": 1 } } })
}

#[test]
fn the_fixed_api_passes_in_every_order_tried() {
    if !built() {
        return;
    }
    let (code, report) = tear_test(&["--schedule", "pct", "--runs", "40"]);
    assert_eq!(code, 0, "{report}");
    assert_eq!(report["passed"], 40, "{report}");
}

#[test]
fn a_race_between_two_orders_is_one_concurrent_step() {
    if !built() {
        return;
    }
    let bug = ["--plant-bug"];
    let (code, report) = tear_test(&["--plant-bug", "--schedule", "pct", "--runs", "50"]);
    assert_eq!(code, 1, "{report}");
    assert_eq!(
        report["failure"]["origin"]["operator"], "assert:every unit is accounted for@/total",
        "{report}"
    );
    assert_eq!(
        steps(&report),
        [json!({ "round": [order(), order()] })],
        "{report}"
    );
    assert_replays(&bug, &report);

    // The race is in the order of the API's awaits, so without a schedule there's nothing to find.
    let (code, report) = tear_test(&["--plant-bug", "--runs", "20"]);
    assert_eq!(code, 0, "{report}");
}

#[test]
fn stock_lost_when_payments_dies_takes_an_order_and_a_cut() {
    if !built() {
        return;
    }
    let bug = ["--bug-name", "stock-lost-on-failure"];
    let (code, report) = tear_test(&[&bug[..], &["--runs", "50"]].concat());
    assert_eq!(code, 1, "{report}");
    assert_eq!(
        steps(&report),
        [
            order(),
            json!({ "payments": { "call": "payments#1", "part": { "kind": "cut" } } })
        ],
        "{report}"
    );
    assert_replays(&bug, &report);
}
