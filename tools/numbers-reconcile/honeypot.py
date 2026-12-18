#!/usr/bin/env python3
"""Register spare 147L numbers with Messaging, pointed at the SMS honeypot (test mode).

A candidate is on 147L and Unassigned in NumberSearch, with no PBX destination on
sfo/sfo2, no router rule, no webtexting destination, not toll-free, no NumberSearch
note about off-net texting and no protected SMSRoute. A number that already has a
registration is only re-pointed when its callback is dead (https://callpipe.com/...)
or it saw no texts in DAYS_SILENT days; anything else is left alone.

Registration goes through Messaging's /client/register with the staff login that
NumberSearch Ingest uses, so it enables SMS at Endstream the same way a PBX would.
Credentials and the honeypot secret are read on acceleratenetworks.com and never
leave it. Existing registrations are backed up on sms.callpipe.com first.

  honeypot.py [--out DIR] [--apply] [--max N]      dry run unless --apply
"""
import argparse, csv, datetime, json, os, shlex, sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import reconcile as R          # noqa: E402
import apply_sms as A          # noqa: E402

HONEYPOT_URL = 'https://numbersearch.acceleratenetworks.com/hooks/sms-honeypot'
MANIFEST = '/var/lib/sms-honeypot/numbers.json'

REGISTER_PY = r'''
import json, sys, urllib.request
cs = json.load(open("/var/www/NumberSearch.Ingest/appsettings.json", encoding="utf-8-sig"))["ConnectionStrings"]
base = cs["MessagingURL"].rstrip("/") + "/"
secret = open("/etc/sms-honeypot/secret").read().strip()
def post(path, body, tok=None):
    h = {"Content-Type": "application/json"}
    if tok: h["Authorization"] = "Bearer " + tok
    req = urllib.request.Request(base + path, json.dumps(body).encode(), h)
    try:
        return json.loads(urllib.request.urlopen(req, timeout=120).read() or b"{}")
    except urllib.error.HTTPError as e:
        try: return json.loads(e.read())
        except Exception: return {"http": e.code}
def login():
    return post("login", {"email": cs["MessagingUsername"], "password": cs["MessagingPassword"]})["accessToken"]
tok = login()
for n in json.load(sys.stdin)["numbers"]:
    body = {"dialedNumber": n, "callbackUrl": CALLBACK, "clientSecret": secret, "email": ""}
    r = post("client/register", body, tok)
    if r.get("http") == 401:  # the access token lasts an hour; a long run outlives it
        tok = login()
        r = post("client/register", body, tok)
    if r.get("http"):
        r["message"] = "HTTP %s" % r["http"]
    print(json.dumps({"number": n, "registered": r.get("registered"), "upstream": r.get("registeredUpstream"),
                      "status": r.get("upstreamStatusDescription"), "message": (r.get("message") or "")[:160]}), flush=True)
'''.replace('CALLBACK', repr(HONEYPOT_URL))

MANIFEST_PY = r'''
import json, os, sys
p = MANIFEST_PATH
old = json.load(open(p)) if os.path.exists(p) else {}
old.update(json.load(sys.stdin))
tmp = p + ".tmp"
with open(tmp, "w") as f: json.dump(old, f)
os.replace(tmp, p); print(len(old))
'''.replace('MANIFEST_PATH', repr(MANIFEST))


def plan(rows, extra):
    last, cb = extra['msg']['last'], extra['msg']['callback']
    wt = set(extra['wt'])
    out = []
    for r in rows:
        n = r['number']
        nse = extra['ns'].get(n, {})
        if not r['on147L'] or nse.get('status') != 'Unassigned':
            continue
        skip = None
        if A.TOLLFREE.match(n):
            skip = 'toll-free'
        elif r['pbx']:
            skip = 'has a PBX destination on %s' % r['pbx']
        elif r['rule']:
            skip = 'has a router rule'
        elif n in wt:
            skip = 'has a webtexting destination'
        elif A.OFFNET_NOTE.search(nse.get('notes', '')):
            skip = 'NumberSearch notes off-net texting'
        elif A.PROTECTED_ROUTE.match(nse.get('sms_route', '')):
            skip = 'SMSRoute ' + nse['sms_route']
        elif cb.get(n) == HONEYPOT_URL:
            skip = 'already on the honeypot'
        elif n in cb and not A.DEAD_CALLBACK.match(cb[n]) and last.get(n):
            skip = 'registered to %s and texted within %d days' % (cb[n][:60], A.DAYS_SILENT)
        prior = 'registered before' if n in cb else ('texted before' if last.get(n) else '')
        out.append(dict(number=n, skip=skip or '', prior=prior, callback=cb.get(n, ''), last=last.get(n, '')))
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    ap.add_argument('--out', default='.')
    ap.add_argument('--apply', action='store_true')
    ap.add_argument('--max', type=int, default=500)
    a = ap.parse_args()
    rows = R.build(R.fetch())
    acts = plan(rows, A.fetch_extra())
    todo = [x for x in acts if not x['skip']][:a.max]
    for x in acts:
        x['result'] = 'skipped' if x['skip'] else ('dry run' if x in todo else 'deferred (cap)')
    if a.apply and todo:
        existing = [x['number'] for x in todo if x['callback']]
        if existing:
            print('backup:', R.run(R.SSH + [R.SMS_HOST, 'python3 -I -'],
                                   A.BACKUP_PY.replace('NUMS_JSON', repr(json.dumps(existing)))
                                   .replace('removed-%s', 'honeypot-repointed-%s')).strip())
        man = {x['number']: {'prior': x['prior'], 'added': datetime.datetime.now(datetime.timezone.utc).isoformat()[:19]}
               for x in todo}
        print('manifest entries:', R.run(R.SSH + [R.NS_HOST, 'python3 -I -c %s' % shlex.quote(MANIFEST_PY)],
                                         json.dumps(man)).strip())
        out = R.run(R.SSH + [R.NS_HOST, 'python3 -I -c %s' % shlex.quote(REGISTER_PY)],
                    json.dumps({'numbers': [x['number'] for x in todo]}), timeout=4 * 3600)
        res = {}
        for line in out.splitlines():
            try:
                j = json.loads(line)
                res[j['number']] = j
            except ValueError:
                pass
        for x in todo:
            j = res.get(x['number'])
            x['result'] = ('FAILED (no answer)' if not j else
                           'registered' if j.get('registered') and j.get('upstream') else
                           'pending-upstream' if j.get('registered') else 'FAILED %s' % j.get('message'))
    os.makedirs(a.out, exist_ok=True)
    fn = os.path.join(a.out, 'honeypot-%s%s.csv' % (datetime.datetime.now().strftime('%Y%m%dT%H%M%S'),
                                                    '' if a.apply else '-dryrun'))
    with open(fn, 'w', newline='') as f:
        w = csv.DictWriter(f, ['number', 'prior', 'callback', 'last', 'skip', 'result'])
        w.writeheader()
        w.writerows(acts)
    from collections import Counter
    print('candidates:', len(acts), 'results:', dict(Counter(x['result'].split(' ')[0] for x in acts)))
    print('skips:', dict(Counter(x['skip'].split(' on ')[0][:40] for x in acts if x['skip'])))
    print('prior use among chosen:', dict(Counter(x['prior'] or 'none' for x in todo)))
    print('wrote', fn)


if __name__ == '__main__':
    main()
