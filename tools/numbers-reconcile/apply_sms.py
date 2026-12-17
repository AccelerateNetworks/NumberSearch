#!/usr/bin/env python3
"""Turn SMS/MMS on and off to match the number lifecycle (phase 2 of numbers-reconcile).

Dry run by default: prints and writes the plan. --apply carries it out, capped per run.

  on   a number live on a PBX (enabled destination, enabled domain) that is ours
       (active on 147L, or Active in NumberSearch) and has no SMS registration:
       register it with Messaging through the PBX's webtexting app (same call as
       app/webtexting/admin.php), callback https://<domain>/app/webtexting/inbound-hook.php.
  fix  registered, but the callback host does not resolve (https://callpipe.com/...),
       and the PBX has a webtexting destination for it: re-register with the domain callback.
  off  registered, but every source agrees the number is gone: not on 147L, NumberSearch
       row exists and is not Active, no PBX destination, no inbound rule, no webtexting
       destination, and no message to or from it in DAYS_SILENT days. Removes the Messaging
       registration (the row is backed up on sms.callpipe.com first).

Never touched: toll-free numbers; numbers whose NumberSearch Notes mention off-net or
third-party texting (OFFNET_NOTE); SMSRoute RouteToEmail or OverrideRouteTo:*. No porting.com,
BulkVS or router writes happen here.

usage: apply_sms.py [--out DIR] [--cache raw.json] [--apply] [--max-on N] [--max-off N] [--only on,fix,off]
"""
import argparse, csv, datetime, json, os, re, sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import reconcile as R  # noqa: E402

DAYS_SILENT = 365
TOLLFREE = re.compile(r'^8(00|33|44|55|66|77|88)')
OFFNET_NOTE = re.compile(r'off[- ]?net|sms|text|messag|mms|twilio|bandwidth|telnyx', re.I)
PROTECTED_ROUTE = re.compile(r'^(RouteToEmail|OverrideRouteTo:)', re.I)
DEAD_CALLBACK = re.compile(r'^https?://callpipe\.com/', re.I)
PBX_HOST = {'sfo': 'root@sfo.callpipe.com', 'sfo2': 'root@sfo2.callpipe.com'}
HELPER = '/usr/local/lib/pbx_sms.php'

NS_EXTRA_SQL = '''select "DialedNumber",coalesce("Notes",''),coalesce("SMSRoute",'') from "OwnedPhoneNumbers";'''
WT_SQL = "select phone_number from webtexting_destinations"
MSG_PY = r'''
import sqlite3,re,json,datetime
c=sqlite3.connect("file:/root/.local/share/Messaging.db?mode=ro",uri=True)
cut=(datetime.datetime.utcnow()-datetime.timedelta(days=%d)).strftime("%%Y-%%m-%%d")
last={}
for f,t,d in c.execute('select "From","To",DateReceivedUTC from Messages where DateReceivedUTC >= ?',(cut,)):
    for x in set(re.findall(r"\d{10,11}",(f or "")+","+(t or ""))):
        x=x[-10:]
        if d>last.get(x,""): last[x]=d
cb={}
for a,u in c.execute("select AsDialed,CallbackUrl from ClientRegistrations"):
    cb[re.sub(r"\D","",a)[-10:]]=u or ""
print(json.dumps({"last":last,"callback":cb}))
''' % DAYS_SILENT
BACKUP_PY = r'''
import sqlite3,json,sys,os,time
nums=json.loads(NUMS_JSON)
c=sqlite3.connect("file:/root/.local/share/Messaging.db?mode=ro",uri=True)
c.row_factory=sqlite3.Row
rows=[dict(r) for r in c.execute("select * from ClientRegistrations") if r["AsDialed"][-10:] in set(nums)]
os.makedirs("/root/sms-registration-backups",mode=0o700,exist_ok=True)
fn="/root/sms-registration-backups/removed-%s.json"%time.strftime("%Y%m%dT%H%M%SZ",time.gmtime())
fd=os.open(fn,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600); os.write(fd,json.dumps(rows).encode()); os.close(fd)
print(fn, len(rows))
'''


def fetch_extra():
    extra = {'ns': {}, 'wt': set()}
    for line in R.run(R.SSH + [R.NS_HOST, R.NS_PSQL], NS_EXTRA_SQL).splitlines():
        p = line.split('|')
        if len(p) >= 3 and R.ten(p[0]):
            extra['ns'][R.ten(p[0])] = {'notes': p[1], 'sms_route': p[2]}
    for pbx, host in PBX_HOST.items():
        out = R.run(R.SSH + [host, 'cd /tmp; sudo -u postgres psql fusionpbx -X -A -t'], WT_SQL)
        extra['wt'] |= {R.ten(x) for x in out.split() if R.ten(x)}
    extra['wt'] = sorted(extra['wt'])
    extra['msg'] = json.loads(R.run(R.SSH + [R.SMS_HOST, 'python3 -I -'], MSG_PY))
    return extra


def plan(rows, extra):
    wt = set(extra['wt'])
    last, cb = extra['msg']['last'], extra['msg']['callback']
    acts = []
    for r in rows:
        n = r['number']
        nse = extra['ns'].get(n, {})
        skip = None
        if TOLLFREE.match(n):
            skip = 'toll-free'
        elif OFFNET_NOTE.search(nse.get('notes', '')):
            skip = 'NumberSearch notes off-net texting: ' + nse['notes'][:60]
        elif PROTECTED_ROUTE.match(nse.get('sms_route', '')):
            skip = 'SMSRoute ' + nse['sms_route']
        ours = r['on147L'] or r['ns_active']
        if r['pbx_live'] and ours and not r['sms'] and r['pbx'] in PBX_HOST and r['domain']:
            acts.append(dict(action='on', number=n, pbx=r['pbx'], domain=r['domain'], skip=skip,
                             why='live on %s, %s, not registered' % (r['pbx'], '147L' if r['on147L'] else r['ns_source'])))
        elif r['sms'] and DEAD_CALLBACK.match(cb.get(n, '')) and n in wt and r['pbx_live'] and r['pbx'] in PBX_HOST:
            acts.append(dict(action='fix', number=n, pbx=r['pbx'], domain=r['domain'], skip=skip,
                             why='callback host callpipe.com does not resolve; webtexting destination exists'))
        elif (r['sms'] and not r['on147L'] and n in extra['ns'] and not r['ns_active'] and not r['pbx']
              and not r['rule'] and n not in wt and not last.get(n)):
            acts.append(dict(action='off', number=n, pbx='', domain='', skip=skip,
                             why='not on 147L, NumberSearch %s, no PBX/rule/webtexting, no texts in %d days'
                                 % (r['ns_status'] or '-', DAYS_SILENT)))
    return acts


def helper(host, *args):
    out, err = '', None
    for attempt in range(4):
        try:
            out = R.run(R.SSH + [host, 'cd /tmp; sudo -u www-data php %s %s' % (HELPER, ' '.join(args))], timeout=120)
            err = None
            break
        except Exception as e:  # ssh to the PBXs drops now and then
            err = str(e)
            import time; time.sleep(5 * (attempt + 1))
    if err:
        return {'ok': False, 'error': err[-200:]}
    line = out.strip().splitlines()[-1] if out.strip() else '{}'
    try:
        return json.loads(line)
    except ValueError:
        return {'ok': False, 'error': line[:200]}


def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    ap.add_argument('--out', default='.')
    ap.add_argument('--cache')
    ap.add_argument('--apply', action='store_true')
    ap.add_argument('--max-on', type=int, default=50)
    ap.add_argument('--max-off', type=int, default=100)
    ap.add_argument('--only', default='on,fix,off')
    ap.add_argument('--source', help='only act on numbers whose why mentions this (e.g. 147L)')
    a = ap.parse_args()
    if a.cache and os.path.exists(a.cache):
        cache = json.load(open(a.cache))
    else:
        cache = {'src': R.fetch(), 'extra': fetch_extra()}
        if a.cache:
            json.dump(cache, open(a.cache, 'w'))
    rows = R.build(cache['src'])
    acts = [x for x in plan(rows, cache['extra']) if x['action'] in a.only.split(',')]
    todo = [x for x in acts if not x['skip'] and (not a.source or a.source in x['why'])]
    caps = {'on': a.max_on, 'fix': a.max_on, 'off': a.max_off}
    used = {'on': 0, 'fix': 0, 'off': 0}
    for x in todo:
        x['result'] = ''
        if used[x['action']] >= caps[x['action']]:
            x['result'] = 'deferred (cap)'
        used[x['action']] += 1
    run_now = [x for x in todo if not x['result']]
    if a.apply:
        off = [x['number'] for x in run_now if x['action'] == 'off']
        if off:
            bk = R.run(R.SSH + [R.SMS_HOST, 'python3 -I -'], BACKUP_PY.replace("NUMS_JSON", repr(json.dumps(off))))
            print('backup on sms.callpipe.com:', bk.strip())
        for x in run_now:
            if x['action'] in ('on', 'fix'):
                res = helper(PBX_HOST[x['pbx']], 'register', x['number'], x['domain'])
                resp = res.get('response') or {}
                if res.get('ok') and resp.get('registered'):
                    x['result'] = 'registered' if resp.get('registeredUpstream') else 'pending-upstream (enable order sent; next run sets routing)'
                else:
                    x['result'] = 'FAILED %s' % json.dumps(res)[:200]
            else:
                res = helper(PBX_HOST['sfo'], 'remove', x['number'])
                x['result'] = 'removed' if res.get('ok') else 'FAILED %s' % json.dumps(res)[:200]
            print(x['action'], x['number'], x['result'])
    else:
        for x in run_now:
            x['result'] = 'dry run'
    os.makedirs(a.out, exist_ok=True)
    stamp = datetime.datetime.now().strftime('%Y%m%dT%H%M%S')
    fn = os.path.join(a.out, 'sms-actions-%s%s.csv' % (stamp, '' if a.apply else '-dryrun'))
    with open(fn, 'w', newline='') as f:
        w = csv.DictWriter(f, ['action', 'number', 'pbx', 'domain', 'why', 'skip', 'result'])
        w.writeheader()
        w.writerows(acts)
    from collections import Counter
    print('plan:', dict(Counter(x['action'] for x in todo)), 'skipped:', dict(Counter(x['action'] for x in acts if x['skip'])),
          'results:', dict(Counter((x['action'], (x.get('result') or 'skipped').split(' ')[0]) for x in acts)))
    print('wrote', fn)


if __name__ == '__main__':
    main()
