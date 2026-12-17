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
