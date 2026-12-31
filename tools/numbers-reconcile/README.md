# Number lifecycle reconcile (phase 1: report only)

`reconcile.py` pulls porting.com (147L), NumberSearch, Messaging registrations,
lcr's inbound rules and the sfo/sfo2 inbound destinations over ssh, joins them
per number and writes `numbers.csv`, `gaps.csv` and `summary.txt`.
It changes nothing. Run it from a host with ssh access to
acceleratenetworks.com, sms.callpipe.com, lcr.callpipe.com, sfo and sfo2.

    python3 tools/numbers-reconcile/reconcile.py --out /tmp/reconcile --cache /tmp/reconcile/raw.json

`--cache` keeps the raw pull so the report can be rerun offline.
Gap codes are listed in `GAPS` in the script.
Inbound rules are read from lcr only: lcr is the single writer for dr_rules
and sbc/sbc3 replicate it.

## Port lifecycle (SMS follow-up for port-ins and port-outs)

`port_lifecycle.py` turns SMS on for numbers that just became ours and takes it away from
numbers that just left. **Dry run by default**: it reads everything (porting.com, the
porting.com webhook spool, NumberSearch, the gateway's registrations, lcr rules, sfo/sfo2,
and read-only Endstream `LongCodeShowRouting` / porting.com number lookups) and writes the
plan, but changes nothing, not even its own state. `--apply` carries the plan out.

    python3 tools/numbers-reconcile/port_lifecycle.py                 # dry run
    python3 tools/numbers-reconcile/port_lifecycle.py --apply --prom /var/lib/prometheus/node-exporter/port_lifecycle.prom

| direction | action | when |
|---|---|---|
| in | `register` | routed to a PBX and has a `webtexting_destinations` row: gateway registration with that domain's inbound hook (also turns SMS on at Endstream) |
| in | `enable_upstream` | routed to a PBX, no web texting: Endstream `DIDSMSEnable` + EPID 265 only, no registration (gateway keeps texts as not onboarded) |
| out | `remove_registration` | confirmed port-out with a registration (row backed up on sms.callpipe.com first) |
| out | `unroute_upstream` | confirmed port-out still routed at Endstream (`DIDUnrouteSMS`, old route logged) |

A port-out needs porting.com's NPAC record to show the number Active on a SPID other than
147L **and** proof we held it (NPAC `SvActivate` from 147L, in last run's 147L inventory, or
an upstream carrier dropped it while NPAC moved it off the SPID it had with us). A number
that left BulkVS for 147L is a port-in. Port-outs are also held for numbers with a web
texting destination or an outbound text in 30 days, toll-free numbers and numbers whose
NumberSearch notes mention off-net texting. If any source fails or the inventory pull is
short, no port-out is planned. Caps: `--max-in 50`, `--max-out 25` per run; held numbers and
capped numbers are carried to the next run.

State (`--state-dir`, default `~/.local/state/port-lifecycle`): `state.json` (webhook cursor,
last inventory and NumberSearch snapshots, pending Endstream retries) and `audit.jsonl` (one
line per action with evidence, old registration, old Endstream route and result). Plans go to
`STATE_DIR/runs/plan-*.jsonl`. Tests: `cd tools/numbers-reconcile && python3 -m unittest test_port_lifecycle`.

`endstream_sms.py` (run on sms.callpipe.com) now reads the Endstream login from
`/etc/numbersearch/messaging.env` and has an `enable` verb; reinstall it at
`/usr/local/lib/endstream_sms.py` before `--apply`.

`apply_sms.py on` registers every live number with the gateway. Since unregistered numbers are
now kept by the gateway as "not onboarded", do not schedule it next to `port_lifecycle.py`;
port_lifecycle only registers numbers with a web texting destination.
