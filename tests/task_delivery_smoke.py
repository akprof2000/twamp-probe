"""Check offline task changes against a configurator and a probe using disposable data."""
import argparse
from contextlib import ExitStack
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import subprocess
import tempfile
from uuid import uuid4

from delivery_smoke import free_url, request, wait


def run(configurator, probe_binary, root):
    manager, probe = free_url(), free_url()
    while manager == probe:
        probe = free_url()
    key = uuid4().hex
    headers = {"X-Api-Key": key, "Content-Type": "application/json"}
    api = manager + "/api/userinterface/"
    probe_api = probe + "/api/probeinterface/"
    services = {}
    inherited = {k: v for k, v in os.environ.items() if not k.upper().startswith(
        ("PROBE__", "DATABASE__", "AUTH__", "CLICKHOUSE__", "COLLECTOR__", "HIGHAVAILABILITY__", "ASPNETCORE_")
    ) and k.upper() != "URLS"}

    def get(url):
        return json.loads(request(url, headers=headers))

    def post(url, body):
        request(url, json.dumps(body).encode(), headers)

    def stop(name):
        process = services.pop(name, None)
        if process:
            process.kill()
            process.wait(timeout=10)

    def job(title, kind="Scheduler"):
        now = datetime.now(timezone.utc)
        return dict(id=str(uuid4()), requestInfo=probe, title=title, type=kind, mode="WinPing",
                    start=(now + timedelta(days=1) if kind == "Scheduler" else now).isoformat(),
                    end=(now + timedelta(days=2)).isoformat(), cronExpression="* * * * *",
                    repeats=1, circles=1, timeoutSec=2, endNode="127.0.0.1")

    with ExitStack() as stack:
        def start(name, binary, url):
            directory = root / name
            directory.mkdir(exist_ok=True)
            settings = {"Urls": url, "Auth": {"ApiKey": key}, "Probe": {"ReconcileIntervalSec": 1, "HttpTimeoutSec": 3}}
            (directory / "appsettings.json").write_text(json.dumps(settings), encoding="utf8")
            log = stack.enter_context((directory / "events.log").open("ab"))
            services[name] = subprocess.Popen([binary], cwd=directory, env=inherited, stdout=log,
                                              stderr=subprocess.STDOUT, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            stack.callback(stop, name)

        start("probe", probe_binary, probe)
        start("manager", configurator, manager)
        wait(lambda: get(probe_api + "tasks") == [] and get(api + "tasks") == [], "new databases")
        post(api + "setinfoclient", {"name": "test", "requestInfo": probe})
        changed, removed, once = job("original"), job("purged"), job("single", "Repeater")
        post(api + "tasks", changed)
        post(api + "tasks", removed)
        wait(lambda: len(get(probe_api + "tasks")) == 2, "initial schedules")
        stop("probe")
        changed["title"] = "updated offline"
        post(api + "tasks", changed)
        request(api + "tasks/" + removed["id"] + "/purge", headers=headers, method="DELETE")
        post(api + "tasks", once)
        stop("manager")

        start("probe", probe_binary, probe)
        wait(lambda: len(get(probe_api + "tasks")) == 2, "probe recovered old schedules")
        start("manager", configurator, manager)
        wait(lambda: [(t["id"], t["title"]) for t in get(probe_api + "tasks")] ==
             [(changed["id"], changed["title"])], "updated schedule and purged task after restart")
        wait(lambda: get(probe_api + "probestate")["pendingResults"] == 1, "one-off task executed")
        jobs = get(api + "tasks")
        assert removed["id"] not in {t["id"] for t in jobs}, "purged task returned through adoption"
        runs = get(probe_api + "taskstatus")["items"]
        next_run = next(t["nextRun"] for t in runs if t["taskId"] == changed["id"])
        assert datetime.fromisoformat(next_run) >= datetime.fromisoformat(changed["start"]), next_run
        # A sender can lose the acknowledgement after the probe has completed the command.
        stop("manager")
        command = job("ack lost", "Repeater")
        command["deliveryId"] = str(uuid4())
        post(probe_api + "setjobs", [command])
        wait(lambda: get(probe_api + "probestate")["pendingResults"] == 2, "one-off result before restart")
        stop("probe")
        start("probe", probe_binary, probe)
        wait(lambda: get(probe_api + "probestate")["pendingResults"] == 2, "durable results")
        post(probe_api + "setjobs", [command])
        marker = job("after retry", "Repeater")
        marker["deliveryId"] = str(uuid4())
        post(probe_api + "setjobs", [marker])
        wait(lambda: get(probe_api + "probestate")["pendingResults"] >= 3, "new command accepted after retry")
        received = [row["taskId"] for row in get(probe_api + "checkdata")["items"]]
        assert sorted(received) == sorted([once["id"], command["id"], marker["id"]]), received
        print("PASS: offline edits, purge, future start and one-off replay across restarts")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("configurator", "probe"):
        parser.add_argument("--" + name, type=lambda p: Path(p).resolve(strict=True), required=True)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        run(args.configurator, args.probe, Path(directory))
