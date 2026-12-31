#!/usr/bin/env python3
"""SMS follow-up for numbers that port in to us or port out (dry run unless --apply).

Port-in (the number became ours: Active on our SPID 147L in porting.com, or newly Active
at an upstream carrier in NumberSearch) and the number is routed to a PBX (lcr inbound
rule or live sfo/sfo2 destination):
  register         it has a webtexting destination on sfo/sfo2: register it with the gateway
                   through that PBX's webtexting login (pbx_sms.php register, the same call as
                   app/webtexting/admin.php), callback https://<domain>/app/webtexting/inbound-hook.php.
                   The gateway's /client/register also turns SMS on at Endstream (DIDSMSEnable,
                   EPID 265) and replays texts that failed in the last 14 days.
  enable_upstream  no webtexting destination: turn SMS on at Endstream only (endstream_sms.py
                   enable). No gateway registration is made, so texts are kept by the gateway as
                   "not onboarded" until the customer is set up for texting.
  Port-ins that are not routed to a PBX (spares) get nothing.

Port-out (positive per-number evidence the number left us):
  remove_registration  the gateway registration is backed up on sms.callpipe.com, then removed
                       (/client/remove through pbx_sms.php remove).
  unroute_upstream     Endstream still routes the number's texts to us: DIDUnrouteSMS, after
                       logging the old route (endstream_sms.py unroute).
  Evidence needed: porting.com's per-number NPAC record (GET /api/number/{tn}) shows the
  number Active on a SPID that is not ours, AND we held it (NPAC SvActivate from 147L,
  it was on 147L in the previous inventory, or NumberSearch shows an upstream carrier
  dropped it while NPAC moved it to a SPID other than the one it had with us), AND no
  upstream carrier still lists it in NumberSearch. A number that moved to 147L is a port-in.
  Anything else is held, never acted on.

Never touched: toll-free numbers, numbers whose NumberSearch Notes mention off-net or third-party
texting, SMSRoute RouteToEmail/OverrideRouteTo, and (port-out) numbers with a webtexting
destination or an outbound text in the last ACTIVE_TEXT_DAYS days (they may text through us
with voice elsewhere: a person decides).

Triggers (what makes a number a candidate; the lookups above are the evidence):
  porting.com webhook spool on acceleratenetworks.com (/var/lib/portcontrol-hooks/*.jsonl):
    Order SvActivate with 147L on one side. SvCreate, Pending, SvCancel, SvConflict and
    PreOrder events never trigger anything.
  porting.com 147L inventory compared with the previous run (new = in, gone = out).
  NumberSearch OwnedPhoneNumbers / PortedPhoneNumbers compared with the previous run.
  --backlog: also every number still registered that NumberSearch no longer holds, and every
    number an upstream carrier dropped (first-run cleanup of port-outs from before this tool).

A dry run reads everything (including read-only Endstream LongCodeShowRouting and porting.com
number lookups) and writes the plan, but changes nothing anywhere: not even its own state.

usage: port_lifecycle.py [--apply] [--state-dir DIR] [--out DIR] [--prom FILE] [--max-in N]
                         [--max-out N] [--max-lookups N] [--lookback-days N] [--backlog]
"""
import argparse
import collections
import datetime
import json
import os
import re
import sys
import tempfile
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import reconcile as R  # noqa: E402

OUR_SPIDS = {'147L'}
# SPIDs our carriers keep our numbers on (BulkVS via Sinch/Inteliquent 505B and Bandwidth 979E,
# Endstream/1stPoint via IP Horizon 515J). A number that moves to one of these may be a carrier-side
# move or a release, never proof of a port-out. upstream_spids() adds every SPID NumberSearch
# records for a number an upstream carrier still lists.
UPSTREAM_SPIDS = frozenset({'505B', '979E', '515J'})
TOLLFREE = re.compile(r'^8(00|33|44|55|66|77|88)')
OFFNET_NOTE = re.compile(r'off[- ]?net|sms|text|messag|mms|twilio|bandwidth|telnyx', re.I)
PROTECTED_ROUTE = re.compile(r'^(RouteToEmail|OverrideRouteTo:)', re.I)
UPSTREAM_PROVIDERS = ('BulkVS', 'FirstPointCom')          # NumberSearch IngestedFrom of carriers we buy from
HELD_STATUSES = ('Active', 'Unassigned', 'Porting In')   # NumberSearch statuses meaning "we hold it"
GONE_STATUSES = ('Cancelled', 'Porting Out')
PBX_HOST = {'sfo': 'root@sfo.callpipe.com', 'sfo2': 'root@sfo2.callpipe.com'}
PBX_HELPER = '/usr/local/lib/pbx_sms.php'
ENDSTREAM = '/usr/local/lib/endstream_sms.py'
UNROUTE_LOG = '/root/sms-registration-backups/endstream-unroute.jsonl'
ACTIVE_TEXT_DAYS = 30
RETRY_MINUTES = 6            # Endstream enables need a few tries minutes apart
MAX_TRIES = 8
MAX_RANGE = 1000             # an SvActivate range wider than this is ignored (logged)
HERE = os.path.dirname(os.path.abspath(__file__))

# ---------------------------------------------------------------------------------------------
# Remote readers. Each runs on the host that holds the data and credentials and prints JSON;
# only numbers and states come back. None of them writes anything.

EVENTS_PY = r'''
import json,glob,os,sys
since=SINCE
out=[]
for fn in sorted(glob.glob("/var/lib/portcontrol-hooks/*.jsonl")):
    if os.path.basename(fn)[:10] < since[:10]: continue
    for line in open(fn,encoding="utf-8"):
        try: e=json.loads(line)
        except ValueError: continue
        rec=e.get("received") or ""
        if rec <= since: continue
        j=e.get("json") or {}
        if j.get("Type")!="Order" or j.get("Action")!="SvActivate": continue
        p=j.get("Payload") or {}
        # whitelist: never copy customer details, PINs or the raw payload
        out.append({"received":rec,"action":j.get("Action"),"status":p.get("Status"),"success":j.get("Success"),
                    "old":p.get("OldSpId"),"new":p.get("NewSpId"),"start":p.get("StartTn"),"stop":p.get("StopTn"),
                    "order":p.get("OrderId"),"ts":j.get("Timestamp")})
print(json.dumps(out))
'''

INVENTORY_PY = R.PC_TOKEN_PY + r'''
rows=[]; total=None
for pg in range(1,400):
    j=pc_get("/api/inventory/getnumbersbyspid?pageNumber=%d&pageSize=100"%pg)
    if total is None: total=j.get("totalRows")
    r=j.get("rows") or j.get("data") or []
    if not r: break
    rows+=r; time.sleep(0.2)
keep=("phoneNumber","spId","status","lrn","activityDate")
print(json.dumps({"total":total,"fetched":len(rows),"rows":[{k:x.get(k) for k in keep} for x in rows]}))
'''

NPAC_PY = R.PC_TOKEN_PY + r'''
out={}
for tn in TNS:
    try:
        j=pc_get("/api/number/%s"%tn)
        out[tn]={k:j.get(k) for k in ("spId","status","lrn","type","originalSpId")}
        h=pc_get("/api/number/%s/history"%tn)
        # subscription versions of this number only (not its block / NPA-NXX), oldest first
        out[tn]["sv"]=[[x.get("activity"),x.get("spId"),(x.get("activityDate") or "")[:19]] for x in h
                       if len(x.get("phoneNumber") or "")==10]
    except Exception as e:
        out[tn]={"error":str(e)[:120]}
    time.sleep(0.15)
print(json.dumps(out))
'''

NS_SQL = ('select "DialedNumber","IngestedFrom","Status",coalesce("SPID",\'\'),coalesce("Notes",\'\'),'
          'coalesce("SMSRoute",\'\') from "OwnedPhoneNumbers";')
PORTED_SQL = ('select "PortedDialedNumber",coalesce("RequestStatus",\'\'),coalesce("Completed",false) '
              'from "PortedPhoneNumbers";')

MSG_PY = r'''
import sqlite3,re,json,datetime
c=sqlite3.connect("file:/root/.local/share/Messaging.db?mode=ro",uri=True)
reg={}
for a,u,up,st,d in c.execute("select AsDialed,CallbackUrl,RegisteredUpstream,UpstreamStatusDescription,DateRegistered from ClientRegistrations"):
    n=re.sub(r"\D","",a or "")[-10:]
    reg[n]={"callback":u or "","upstream":bool(up),"status":(st or "")[:60],"registered_at":d or ""}
cut=(datetime.datetime.utcnow()-datetime.timedelta(days=DAYS)).strftime("%Y-%m-%d")
out={}
for f,d in c.execute('select "From",DateReceivedUTC from Messages where MessageSource=1 and DateReceivedUTC >= ?',(cut,)):
    n=re.sub(r"\D","",f or "")[-10:]
    if d>out.get(n,""): out[n]=d
print(json.dumps({"reg":reg,"last_out":out}))
'''

WT_SQL = ("select regexp_replace(w.phone_number,'^\\+?1',''), coalesce(d.domain_name,''), "
          "coalesce(d.domain_enabled::text,'') from webtexting_destinations w left join v_domains d using (domain_uuid)")

BACKUP_PY = r'''
import sqlite3,json,os,time
nums=set(NUMS)
c=sqlite3.connect("file:/root/.local/share/Messaging.db?mode=ro",uri=True)
c.row_factory=sqlite3.Row
rows=[dict(r) for r in c.execute("select * from ClientRegistrations") if r["AsDialed"][-10:] in nums]
os.makedirs("/root/sms-registration-backups",mode=0o700,exist_ok=True)
fn="/root/sms-registration-backups/port-out-%s.json"%time.strftime("%Y%m%dT%H%M%SZ",time.gmtime())
fd=os.open(fn,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600); os.write(fd,json.dumps(rows).encode()); os.close(fd)
print(json.dumps({"file":fn,"rows":len(rows)}))
'''


def read_json(path):
    with open(path) as f:
        return json.load(f)


def read_text(path):
    with open(path) as f:
        return f.read()


def _remote_json(host, script, timeout=900):
    return json.loads(R.run(R.SSH + [host, 'python3 -I -'], script, timeout=timeout))


def fetch(since, lookback_floor):
    """Pull every source once. Returns (src, source_ok). A source that fails is recorded, not fatal:
    the planner then refuses port-outs (fail closed)."""
    src, ok = {}, {}

    def grab(name, fn):
        try:
            src[name] = fn()
            ok[name] = True
        except Exception as e:  # noqa: BLE001 - one source down must not hide the others
            src[name] = None
            ok[name] = False
            print('source %s FAILED: %s' % (name, str(e)[-300:]), file=sys.stderr)

    ev_since = max(since or '', lookback_floor)
    grab('events', lambda: _remote_json(R.NS_HOST, EVENTS_PY.replace('SINCE', repr(ev_since))))
    grab('inventory', lambda: _remote_json(R.NS_HOST, INVENTORY_PY))

    def ns():
        out = {}
        for line in R.run(R.SSH + [R.NS_HOST, R.NS_PSQL], NS_SQL).splitlines():
            p = line.split('|')
            n = R.ten(p[0]) if p else None
            if n and len(p) >= 6:
                # one number can have rows from several providers: keep the one that says we hold it
                row = {'from': p[1], 'status': p[2], 'spid': p[3], 'notes': p[4], 'sms_route': p[5]}
                cur = out.get(n)
                if cur is None or (row['status'] in HELD_STATUSES and cur['status'] not in HELD_STATUSES):
                    out[n] = row
        return out
    grab('ns', ns)

    def ported():
        out = {}
        for line in R.run(R.SSH + [R.NS_HOST, R.NS_PSQL], PORTED_SQL).splitlines():
            p = line.split('|')
            n = R.ten(p[0]) if p else None
            if n and len(p) >= 3:
                done = p[1].upper() == 'COMPLETE' or R.truthy(p[2])
                out[n] = out.get(n, False) or done
        return out
    grab('ported', ported)
    grab('msg', lambda: _remote_json(R.SMS_HOST, MSG_PY.replace('DAYS', str(ACTIVE_TEXT_DAYS))))

    def rules():
        out = {}
        txt = R.run(R.SSH + ['root@lcr.callpipe.com',
                             'mysql -N -B kamailio -e "select prefix, gwlist from dr_rules where groupid=9000"'])
        for line in txt.splitlines():
            prefix, _, gwlist = line.partition('\t')
            n = R.ten(prefix)
            if n and len(re.sub(r'\D', '', prefix)) >= 10:
                g = gwlist.strip().lstrip('#')
                out[n] = R.GWGROUP_PBX.get(g, 'gw' + g)
        return out
    grab('rules', rules)

    def pbx():
        dest, wt = {}, {}
        for name in ('sfo', 'sfo2'):
            out = R.run(R.SSH + [name, 'cd /tmp; sudo -u postgres psql fusionpbx -X -A -t -F"|"'], R.PBX_SQL)
            for line in out.splitlines():
                p = line.split('|')
                n = R.ten(p[0]) if p else None
                if n and len(p) >= 5:
                    live = R.truthy(p[2]) and (p[4] == '' or R.truthy(p[4]))
                    cur = dest.get(n)
                    if cur is None or (live and not cur['live']):
                        dest[n] = {'pbx': name, 'domain': p[1], 'live': live}
            out = R.run(R.SSH + [name, 'cd /tmp; sudo -u postgres psql fusionpbx -X -A -t -F"|"'], WT_SQL)
            for line in out.splitlines():
                p = line.split('|')
                n = R.ten(p[0]) if p else None
                if n and len(p) >= 3 and p[1]:
                    wt.setdefault(n, {'pbx': name, 'domain': p[1], 'domain_enabled': p[2] in ('', 't', 'true')})
        return {'dest': dest, 'wt': wt}
    grab('pbx', pbx)
    return src, ok


def npac_lookup(tns):
    if not tns:
        return {}
    return _remote_json(R.NS_HOST, NPAC_PY.replace('TNS', repr(sorted(tns))), timeout=3600)


def upstream_show(tns, script_path=None):
    """Read-only LongCodeShowRouting for each number. Uses the endstream_sms.py from this checkout
    piped over ssh (so a dry run needs nothing installed); --apply uses the installed copy."""
    if not tns:
        return {}
    out = {}
    tns = sorted(tns)
    for i in range(0, len(tns), 200):
        chunk = tns[i:i + 200]
        if script_path:
            txt = R.run(R.SSH + [R.SMS_HOST, 'python3 -I - show ' + ' '.join(chunk)],
                        read_text(script_path), timeout=1800)
        else:
            txt = R.run(R.SSH + [R.SMS_HOST, 'python3 -I %s show %s' % (ENDSTREAM, ' '.join(chunk))], timeout=1800)
        for line in txt.splitlines():
            try:
                j = json.loads(line)
            except ValueError:
                continue
            q = ((j.get('route') or {}).get('QueryResult') or {})
            out[j.get('number')] = {'routed': bool(j.get('routed')), 'code': q.get('code'),
                                    'text': (q.get('text') or '')[:60],
                                    'epid': (j.get('route') or {}).get('epid'), 'error': j.get('error')}
    return out


# ---------------------------------------------------------------------------------------------
# Pure planning (unit tested in test_port_lifecycle.py).

def expand(start, stop):
    a, b = R.ten(start or ''), R.ten(stop or start or '')
    if not a or not b:
        return []
    lo, hi = int(a), int(b)
    if hi < lo or hi - lo >= MAX_RANGE:
        return []
    return ['%010d' % x for x in range(lo, hi + 1)]


def event_direction(ev):
    """'in', 'out' or None for one whitelisted webhook event. Only SvActivate moves a number;
    Success is not used (NPAC notices carry Success false with Status Active)."""
    if ev.get('action') != 'SvActivate':
        return None
    old, new = ev.get('old'), ev.get('new')
    if new in OUR_SPIDS and old not in OUR_SPIDS:
        return 'in'
    if old in OUR_SPIDS and new and new not in OUR_SPIDS:
        return 'out'
    return None


def inventory_map(inv):
    """{number: row} of numbers Active on our SPID, or None when the pull is incomplete."""
    if not inv or inv.get('total') is None or inv.get('fetched', 0) < inv['total']:
        return None
    return {R.ten(r['phoneNumber']): r for r in inv['rows']
            if R.ten(r.get('phoneNumber') or '') and r.get('spId') in OUR_SPIDS and r.get('status') == 'Active'}


def candidates(src, ok, state, backlog=False):
    """{number: {'in': [triggers], 'out': [triggers]}}"""
    cand = collections.defaultdict(lambda: {'in': [], 'out': []})
    for ev in (src.get('events') or []):
        d = event_direction(ev)
        if d:
            for n in expand(ev.get('start'), ev.get('stop')):
                cand[n][d].append('npac-svactivate %s>%s %s' % (ev.get('old'), ev.get('new'), (ev.get('received') or '')[:16]))
    inv = inventory_map(src.get('inventory'))
    prev_inv = set(state.get('inventory') or [])
    if inv is not None and prev_inv:
        for n in set(inv) - prev_inv:
            cand[n]['in'].append('inventory new on 147L')
        for n in prev_inv - set(inv):
            cand[n]['out'].append('inventory gone from 147L')
    ns = src.get('ns') or {}
    prev_ns = state.get('ns') or {}
    if ok.get('ns') and prev_ns:
        for n, row in ns.items():
            was = prev_ns.get(n)
            if row['from'] in UPSTREAM_PROVIDERS and row['status'] == 'Active' and (was is None or was[1] != 'Active'):
                cand[n]['in'].append('NumberSearch %s now Active' % row['from'])
            if was and was[0] in UPSTREAM_PROVIDERS and was[1] in HELD_STATUSES and row['status'] in GONE_STATUSES:
                cand[n]['out'].append('NumberSearch %s %s -> %s' % (was[0], was[1], row['status']))
    ported = src.get('ported') or {}
    prev_ported = set(state.get('ported_complete') or [])
    if ok.get('ported') and state.get('ported_complete') is not None:
        for n, done in ported.items():
            if done and n not in prev_ported:
                cand[n]['in'].append('NumberSearch port request complete')
    if backlog and ok.get('ns') and ok.get('msg') and inv is not None:
        # numbers that may have left before this tool ran: still registered with the gateway, or
        # dropped by an upstream carrier (their Endstream route may outlive the registration)
        reg = (src.get('msg') or {}).get('reg') or {}
        for n in reg:
            row = ns.get(n)
            if n not in inv and (row is None or row['status'] not in HELD_STATUSES):
                cand[n]['out'].append('backlog: registered, not held')
        for n, row in ns.items():
            if n not in inv and n not in reg and row['from'] in UPSTREAM_PROVIDERS and row['status'] in GONE_STATUSES:
                cand[n]['out'].append('backlog: %s %s' % (row['from'], row['status']))
    # a number of ours that becomes routed to a PBX (or gets a web texting destination) after it
    # ported in: spares are usually set up days after the port
    if ok.get('rules') and ok.get('pbx') and state.get('routed') is not None:
        now_routed = routed_set(src)
        for n in now_routed - set(state['routed']):
            nsrow = ns.get(n) or {}
            if (inv is not None and n in inv) or (nsrow.get('from') in UPSTREAM_PROVIDERS and nsrow.get('status') in HELD_STATUSES):
                cand[n]['in'].append('newly routed to a PBX')
    if ok.get('pbx') and state.get('wt') is not None:
        for n in set(((src.get('pbx') or {}).get('wt') or {})) - set(state['wt']):
            nsrow = ns.get(n) or {}
            if (inv is not None and n in inv) or (nsrow.get('from') in UPSTREAM_PROVIDERS and nsrow.get('status') in HELD_STATUSES):
                cand[n]['in'].append('new web texting destination')
    for n, t in state.get('pending', {}).items():
        cand[n]['in'].append('retry %s (try %d)' % (t.get('action'), t.get('tries', 0) + 1))
    for n, t in (state.get('carry') or {}).items():
        # held last time for a passing reason (cap, failed lookup, failed source, failed action): look again
        for side in ('in', 'out'):
            for x in t.get(side, []):
                if x not in cand[n][side]:
                    cand[n][side].append(x)
    return dict(cand)


TRANSIENT_HOLDS = ('Endstream route unknown', 'NPAC lookup', 'a source failed', 'not ours yet')
CARRY_DAYS = 7
# holds a person should look at: kept in state['review'] and counted in port_lifecycle_review_open
REVIEW_HOLDS = ('webtexting destination', 'sent a text through us', 'ambiguous: now on')


def routed_set(src):
    pbx = src.get('pbx') or {}
    return ({n for n, g in (src.get('rules') or {}).items() if g in PBX_HOST}
            | {n for n, x in (pbx.get('dest') or {}).items() if x.get('live') and x.get('pbx') in PBX_HOST})


def carry_over(decisions, cand, old_carry=None, now=None):
    """Triggers to keep for the next run: numbers deferred by the cap, held for a passing reason or
    whose action failed. Without this the advanced event cursor would forget them. Dropped after
    CARRY_DAYS so a number that never settles does not stay forever."""
    old_carry = old_carry or {}
    now = now or datetime.datetime.now(datetime.timezone.utc)
    out = {}
    for d in decisions:
        if d.get('deferred') or (d['hold'] or '').startswith(TRANSIENT_HOLDS) or any(
                x.get('result') in ('waiting-retry', 'failed') for x in d['actions']):
            n = d['number']
            since = (old_carry.get(n) or {}).get('since') or now.isoformat()
            if since < (now - datetime.timedelta(days=CARRY_DAYS)).isoformat():
                continue
            t = cand[n]
            out[n] = {'since': since}
            out[n].update({side: [x for x in t[side] if not x.startswith('retry ')] for side in ('in', 'out')})
    return out


def review_list(decisions, old=None, now=None):
    """Numbers held for a person (port-out with web texting / recent texts / moved onto a carrier SPID)."""
    old = old or {}
    now = (now or datetime.datetime.now(datetime.timezone.utc)).isoformat()
    out = {}
    for d in decisions:
        hold = d['hold'] or ''
        strong = any(t.startswith(('npac-svactivate', 'inventory gone')) for t in d['triggers'])
        if d['direction'] == 'out' and hold.startswith(REVIEW_HOLDS) and (strong or not hold.startswith('ambiguous')):
            out[d['number']] = {'hold': d['hold'], 'since': (old.get(d['number']) or {}).get('since') or now}
    # keep earlier entries this run did not look at again
    for n, v in old.items():
        out.setdefault(n, v)
    return out


def upstream_spids(ns):
    return UPSTREAM_SPIDS | {r['spid'] for r in (ns or {}).values()
                             if r.get('spid') and r.get('from') in UPSTREAM_PROVIDERS and r.get('status') in HELD_STATUSES}


def history_proof(np, carrier_spids, upstream_row):
    """From porting.com's NPAC history: did the number move from us to the SPID it is on now?
    Returns (proof text or None, reason when not)."""
    sv = [x for x in (np.get('sv') or []) if x and x[0] in ('new', 'modify', 'delete')]
    if not sv:
        return None, 'no NPAC subscription history'
    if sv[-1][0] == 'delete':
        return None, 'last NPAC change is a delete (released / snapback)'
    last = sv[-1]
    if last[1] != np.get('spId'):
        return None, 'NPAC history ends on %s, record says %s' % (last[1], np.get('spId'))
    before = [x for x in sv[:-1] if x[1] and x[1] != last[1]]
    if not before:
        return None, 'never on another SPID before %s' % last[1]
    prev = before[-1]
    if prev[1] in OUR_SPIDS:
        return 'NPAC history: %s -> %s on %s' % (prev[1], last[1], last[2][:10]), None
    if prev[1] in carrier_spids and upstream_row:
        return 'NPAC history: %s (with %s) -> %s on %s' % (prev[1], upstream_row, last[1], last[2][:10]), None
    return None, 'previous SPID %s is not ours%s' % (prev[1], '' if upstream_row else ' and no carrier of ours listed it')


def callback_for(domain):
    return 'https://%s/app/webtexting/inbound-hook.php?provider=accelerate-networks' % domain


def same_callback(a, b):
    strip = lambda u: (u or '').split('?')[0].rstrip('/').lower()  # noqa: E731
    return strip(a) == strip(b)


def skip_reason(n, nsrow):
    nsrow = nsrow or {}
    if TOLLFREE.match(n):
        return 'toll-free'
    if OFFNET_NOTE.search(nsrow.get('notes', '')):
        return 'NumberSearch notes mention off-net texting'
    if PROTECTED_ROUTE.match(nsrow.get('sms_route', '')):
        return 'SMSRoute ' + nsrow['sms_route'].split(':')[0]
    return None


def decide(n, trig, src, ok, inv, npac, upstream, state, now, carrier_spids=UPSTREAM_SPIDS):
    """One decision per number: {'number','direction','actions':[...],'hold':reason|None,'evidence':[...],'old':{...}}"""
    ns = (src.get('ns') or {}).get(n)
    msg = src.get('msg') or {}
    reg = (msg.get('reg') or {}).get(n)
    pbx = src.get('pbx') or {}
    dest = (pbx.get('dest') or {}).get(n)
    wt = (pbx.get('wt') or {}).get(n)
    rule = (src.get('rules') or {}).get(n)
    up = (upstream or {}).get(n)
    np = (npac or {}).get(n)
    d = {'number': n, 'direction': None, 'actions': [], 'hold': None, 'evidence': [], 'triggers': trig['in'] + trig['out'],
         'old': {'registration': reg and {'callback': reg['callback'], 'upstream': reg['upstream'], 'status': reg['status']},
                 'upstream_route': up, 'npac': np, 'ns': ns and {'from': ns['from'], 'status': ns['status'], 'spid': ns['spid']}}}
    on147 = inv is not None and n in inv
    held_upstream = bool(ns and ns['from'] in UPSTREAM_PROVIDERS and ns['status'] in HELD_STATUSES)
    skip = skip_reason(n, ns)

    # Which way did it go? Current facts decide, the trigger only made it a candidate.
    # 'Pooled' = a number of a thousands-block we hold that never had its own SV: ours too
    if on147 or (np and np.get('spId') in OUR_SPIDS and np.get('status') in ('Active', 'Pooled')) or held_upstream:
        d['direction'] = 'in'
        if on147:
            d['evidence'].append('porting.com inventory: Active on 147L')
        if held_upstream:
            d['evidence'].append('NumberSearch: %s %s' % (ns['from'], ns['status']))
        if not trig['in']:
            # was an out trigger, but the number is ours: e.g. left BulkVS for 147L (mass port)
            d['hold'] = 'out trigger but number is ours (%s)' % '; '.join(d['evidence'])
            d['direction'] = 'out-but-ours'
            return d
        if skip:
            d['hold'] = skip
            return d
        if not all(ok.get(k) for k in ('rules', 'pbx', 'msg')):
            d['hold'] = 'a source failed this run: port-in waits (fail closed)'
            return d
        routed = (rule in PBX_HOST) or bool(dest and dest['live'] and dest['pbx'] in PBX_HOST)
        if not routed:
            d['hold'] = 'spare: not routed to a PBX (no inbound rule, no live destination)'
            return d
        if up is None or up.get('error'):
            d['hold'] = 'Endstream route unknown (lookup %s)' % ('failed' if up else 'not run: cap')
            return d
        if wt and wt['domain_enabled']:
            want = callback_for(wt['domain'])
            if not reg or not same_callback(reg['callback'], want) or not up['routed']:
                d['actions'].append({'action': 'register', 'pbx': wt['pbx'], 'domain': wt['domain'],
                                     'why': ('not registered' if not reg else
                                             'callback differs' if not same_callback(reg['callback'], want) else
                                             'Endstream not routed: %s' % up['text'])})
        elif not up['routed']:
            d['actions'].append({'action': 'enable_upstream', 'why': 'Endstream: %s' % (up['text'] or 'not routed')})
        if not d['actions']:
            d['hold'] = 'ok: already right'
        return d

    if not trig['out']:
        d['direction'] = 'in-not-ours'
        d['hold'] = 'not ours yet: in trigger, but inventory/NPAC/NumberSearch do not show it ours'
        return d
    d['direction'] = 'out'
    # Port-out: needs a live NPAC record on someone else's SPID.
    if not ok.get('inventory') or inv is None or not all(ok.get(k) for k in ('ns', 'msg', 'pbx', 'events')):
        d['hold'] = 'a source failed this run: no port-outs (fail closed)'
        return d
    if skip:
        d['hold'] = skip
        return d
    if not np or np.get('error'):
        d['hold'] = 'NPAC lookup %s' % ('failed' if np else 'not run: cap')
        return d
    if np.get('status') != 'Active' or not np.get('spId') or np.get('spId') in OUR_SPIDS:
        d['hold'] = 'NPAC record not Active on another SPID (%s %s)' % (np.get('spId'), np.get('status'))
        return d
    if np['spId'] in carrier_spids:
        d['hold'] = 'ambiguous: now on %s, a SPID our carriers use (carrier-side move or release)' % np['spId']
        return d
    held_by_us = any(t.startswith('npac-svactivate') or t.startswith('inventory gone') for t in trig['out'])
    upstream_row = ('%s %s' % (ns['from'], ns['status'])) if (
        ns and ns['from'] in UPSTREAM_PROVIDERS and ns['status'] in GONE_STATUSES) else None
    proof, why_not = history_proof(np, carrier_spids, upstream_row)
    if proof:
        d['evidence'].append(proof)
    elif not held_by_us:
        d['hold'] = 'ambiguous: NPAC %s, %s' % (np['spId'], why_not)
        return d
    d['evidence'].append('NPAC: Active on %s' % np['spId'])
    if (dest and dest['live']) or rule:
        d['evidence'].append('note: voice still set up here (%s)' % ', '.join(
            x for x in (dest and dest['live'] and 'live destination on %s' % dest['pbx'], rule and 'lcr rule -> %s' % rule) if x))
    d['evidence'] += [t for t in trig['out'] if not t.startswith('backlog')]
    if skip:
        d['hold'] = skip
        return d
    if wt:
        d['hold'] = 'webtexting destination on %s (%s): may text through us with voice elsewhere' % (wt['pbx'], wt['domain'])
        return d
    last_out = (msg.get('last_out') or {}).get(n)
    if last_out:
        d['hold'] = 'sent a text through us %s (within %d days)' % (last_out[:10], ACTIVE_TEXT_DAYS)
        return d
    if reg:
        d['actions'].append({'action': 'remove_registration', 'why': 'callback %s' % (reg['callback'][:80])})
    if up is None or up.get('error'):
        d['actions'].append({'action': 'unroute_upstream', 'why': 'Endstream route not read (lookup %s): unroute logs it'
                             % ('failed' if up else 'skipped')})
    elif up['routed']:
        d['actions'].append({'action': 'unroute_upstream', 'why': 'Endstream routes to EPID %s' % up['epid']})
    if not d['actions']:
        d['hold'] = 'ok: nothing left to remove'
    return d


def apply_caps(decisions, max_in, max_out):
    used = collections.Counter()
    for d in decisions:
        if not d['actions']:
            continue
        kind = 'in' if d['direction'] == 'in' else 'out'
        cap = max_in if kind == 'in' else max_out
        if used[kind] >= cap:
            d['deferred'] = True
        else:
            used[kind] += 1
    return decisions


# ---------------------------------------------------------------------------------------------
# Actions (only with --apply).

def pbx_helper(pbx, *args):
    last = None
    for attempt in range(3):
        try:
            out = R.run(R.SSH + [PBX_HOST[pbx], 'cd /tmp; sudo -u www-data php %s %s' % (PBX_HELPER, ' '.join(args))], timeout=180)
            line = out.strip().splitlines()[-1] if out.strip() else '{}'
            return json.loads(line)
        except Exception as e:  # noqa: BLE001
            last = str(e)[-200:]
            time.sleep(5 * (attempt + 1))
    return {'ok': False, 'error': last}


def endstream(verb, n):
    try:
        out = R.run(R.SSH + [R.SMS_HOST, 'python3 -I %s %s %s | tee -a %s' % (ENDSTREAM, verb, n, UNROUTE_LOG)], timeout=180)
        return json.loads(out.strip().splitlines()[-1])
    except Exception as e:  # noqa: BLE001
        return {'ok': False, 'error': str(e)[-200:]}


def run_action(d, a):
    n = d['number']
    if a['action'] == 'register':
        res = pbx_helper(a['pbx'], 'register', n, a['domain'])
        resp = res.get('response') or {}
        if res.get('ok') and resp.get('registered'):
            return ('ok' if resp.get('registeredUpstream') else 'pending'), {'callback': res.get('callbackUrl')}
        return 'failed', {'error': json.dumps(res)[-300:]}
    if a['action'] == 'enable_upstream':
        res = endstream('enable', n)
        if not res.get('ok'):
            return 'failed', {'error': json.dumps(res.get('error') or res)[-300:]}
        return ('pending' if res.get('pending') else 'ok'), {'route_before': res.get('route'), 'route_after': res.get('after')}
    if a['action'] == 'remove_registration':
        bk = _remote_json(R.SMS_HOST, BACKUP_PY.replace('NUMS', repr([n])))
        res = pbx_helper('sfo', 'remove', n)
        return ('ok' if res.get('ok') else 'failed'), {'backup': bk, 'response': res}
    if a['action'] == 'unroute_upstream':
        res = endstream('unroute', n)
        return ('ok' if res.get('ok') else 'failed'), {'route_before': res.get('route'), 'response': res.get('unroute') or res.get('error')}
    return 'failed', {'error': 'unknown action'}


# ---------------------------------------------------------------------------------------------

def mask(n):
    return n[:3] + '***' + n[-4:] if n and len(n) == 10 else n


def write_prom(path, metrics):
    if not path:
        return
    lines = []
    seen = set()
    for name, labels, value, help_ in metrics:
        if name not in seen:
            lines.append('# HELP %s %s' % (name, help_))
            lines.append('# TYPE %s gauge' % name)
            seen.add(name)
        lab = ','.join('%s="%s"' % (k, str(v).replace('"', "'")) for k, v in sorted(labels.items()))
        lines.append('%s%s %s' % (name, '{%s}' % lab if lab else '', value))
    d = os.path.dirname(os.path.abspath(path))
    fd, tmp = tempfile.mkstemp(dir=d, prefix='.port_lifecycle.')
    with os.fdopen(fd, 'w') as f:
        f.write('\n'.join(lines) + '\n')
    os.chmod(tmp, 0o644)
    os.replace(tmp, path)


def atomic_json(path, obj):
    d = os.path.dirname(os.path.abspath(path))
    os.makedirs(d, exist_ok=True)
    fd, tmp = tempfile.mkstemp(dir=d, prefix='.state.')
    with os.fdopen(fd, 'w') as f:
        json.dump(obj, f)
    os.replace(tmp, path)


def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    ap.add_argument('--apply', action='store_true', help='carry out the plan (default: dry run, nothing changes)')
    ap.add_argument('--state-dir', default=os.path.expanduser('~/.local/state/port-lifecycle'))
    ap.add_argument('--out', default=None, help='where to write the plan (default: STATE_DIR/runs)')
    ap.add_argument('--prom', help='node_exporter textfile to write (atomic), e.g. /var/lib/prometheus/node-exporter/port_lifecycle.prom')
    ap.add_argument('--max-in', type=int, default=50, help='port-in numbers acted on per run')
    ap.add_argument('--max-out', type=int, default=25, help='port-out numbers acted on per run')
    ap.add_argument('--max-lookups', type=int, default=400, help='Endstream and NPAC lookups per run (each)')
    ap.add_argument('--lookback-days', type=int, default=7, help='webhook events read on the first run')
    ap.add_argument('--backlog', action='store_true', help='also check registered numbers NumberSearch no longer holds')
    ap.add_argument('--cache', help='dry run only: read/write the raw pull here')
    a = ap.parse_args()
    if a.apply and a.cache:
        sys.exit('--apply works on a fresh pull only')
    now = datetime.datetime.now(datetime.timezone.utc)
    run_id = now.strftime('%Y%m%dT%H%M%SZ')
    state_path = os.path.join(a.state_dir, 'state.json')
    state = read_json(state_path) if os.path.exists(state_path) else {}
    floor = (now - datetime.timedelta(days=a.lookback_days)).isoformat()
    if a.cache and os.path.exists(a.cache):
        cache = read_json(a.cache)
    else:
        src, ok = fetch(state.get('event_cursor'), floor)
        cache = {'src': src, 'ok': ok, 'pulled': now.isoformat()}
    src, ok = cache['src'], cache['ok']
    inv = inventory_map(src.get('inventory'))
    if src.get('inventory') is not None and inv is None:
        ok['inventory'] = False
        print('inventory incomplete: %s of %s rows' % (src['inventory'].get('fetched'), src['inventory'].get('total')), file=sys.stderr)
    cand = candidates(src, ok, state, backlog=a.backlog)

    # Lookups (read-only), capped. Port-ins need the Endstream route of routed numbers; port-outs need NPAC + route.
    ns, pbx = src.get('ns') or {}, src.get('pbx') or {}
    def routed(n):
        return (src.get('rules') or {}).get(n) in PBX_HOST or bool(((pbx.get('dest') or {}).get(n) or {}).get('live'))
    # toll-free numbers are not in NPAC (porting.com answers 400) and are never acted on
    need_np = sorted(n for n, t in cand.items() if t['out'] and not TOLLFREE.match(n) and not (inv is not None and n in inv))
    if 'npac' not in cache:
        cache['npac'] = npac_lookup(need_np[:a.max_lookups]) if need_np else {}
    def moved_away(n):
        np = cache['npac'].get(n) or {}
        return np.get('status') == 'Active' and np.get('spId') and np.get('spId') not in OUR_SPIDS | upstream_spids(ns)
    ours_in = lambda n: (inv is not None and n in inv) or ((ns.get(n) or {}).get('from') in UPSTREAM_PROVIDERS  # noqa: E731
                                                          and (ns.get(n) or {}).get('status') in HELD_STATUSES)
    need_up = sorted(n for n, t in cand.items() if not skip_reason(n, ns.get(n)) and (
        (t['in'] and ours_in(n) and routed(n)) or (t['out'] and not ours_in(n) and moved_away(n))))
    if 'upstream' not in cache:
        cache['upstream'] = upstream_show(need_up[:a.max_lookups], None if a.apply else os.path.join(HERE, 'endstream_sms.py')) if need_up else {}
    if a.cache:
        atomic_json(a.cache, cache)
    ok['npac'] = all(not v.get('error') for n, v in cache['npac'].items() if not TOLLFREE.match(n))
    ok['endstream'] = all(not v.get('error') for v in cache['upstream'].values())

    carrier_spids = upstream_spids(ns)
    decisions = [decide(n, cand[n], src, ok, inv, cache['npac'], cache['upstream'], state, now, carrier_spids) for n in sorted(cand)]
    apply_caps(decisions, a.max_in, a.max_out)

    out_dir = a.out or os.path.join(a.state_dir, 'runs')
    os.makedirs(out_dir, exist_ok=True)
    if a.apply:
        os.makedirs(a.state_dir, mode=0o700, exist_ok=True)
    audit_path = os.path.join(a.state_dir, 'audit.jsonl')
    results = collections.Counter()
    pending = dict(state.get('pending') or {})
    for d in decisions:
        for act in d['actions']:
            act['result'] = 'dry-run' if not a.apply else ('deferred-cap' if d.get('deferred') else None)
        if not a.apply or d.get('deferred') or not d['actions']:
            continue
        n = d['number']
        tries = pending.get(n, {}).get('tries', 0)
        if n in pending and pending[n].get('stuck'):
            # gave up after MAX_TRIES: no more enable orders; port_lifecycle_pending_stuck alerts a person.
            # The route is still read each run, so the entry clears once Endstream routes it.
            for act in d['actions']:
                act['result'] = 'stuck'
            continue
        if n in pending and pending[n].get('next', '') > now.isoformat():
            for act in d['actions']:
                act['result'] = 'waiting-retry'
            continue
        for act in d['actions']:
            res, detail = run_action(d, act)
            act['result'], act['detail'] = res, detail
            results[(act['action'], res)] += 1
            if res == 'pending' or (res == 'failed' and d['direction'] == 'in'):
                pending[n] = {'action': act['action'], 'tries': tries + 1,
                              'next': (now + datetime.timedelta(minutes=RETRY_MINUTES)).isoformat(), 'stuck': tries + 1 >= MAX_TRIES}
            elif res == 'ok':
                pending.pop(n, None)
            with open(audit_path, 'a') as f:
                f.write(json.dumps({'run': run_id, 'number': n, 'direction': d['direction'], 'action': act['action'],
                                    'why': act['why'], 'evidence': d['evidence'], 'triggers': d['triggers'],
                                    'old': d['old'], 'result': res, 'detail': detail}) + '\n')
            if res == 'failed':
                break
    for n in list(pending):
        if n not in cand:
            continue
        dd = next((d for d in decisions if d['number'] == n), None)
        if dd and not dd['actions'] and (dd['hold'] or '').startswith('ok'):
            pending.pop(n, None)

    # plan file (full numbers: internal) + summary
    fn = os.path.join(out_dir, 'plan-%s%s.jsonl' % (run_id, '' if a.apply else '-dryrun'))
    with open(fn, 'w') as f:
        for d in decisions:
            f.write(json.dumps(d) + '\n')
    C = collections.Counter
    by_action = C((d['direction'], act['action'], act.get('result')) for d in decisions for act in d['actions'])
    by_hold = C((d['direction'], re.sub(r'\(.*|: .*', '', d['hold'] or '').strip()) for d in decisions if d['hold'])
    trig_count = C()
    for n, t in cand.items():
        for side in ('in', 'out'):
            for x in set(re.sub(r' \d.*|>.*|\(.*', '', y).strip() for y in t[side]):
                trig_count[(side, x)] += 1
    print('port lifecycle %s %s: %d candidates, sources %s' % (run_id, 'APPLY' if a.apply else 'dry run', len(cand),
                                                                 ' '.join('%s=%s' % (k, 'ok' if v else 'FAILED') for k, v in sorted(ok.items()))))
    for k, v in sorted(trig_count.items()):
        print('  trigger %-4s %-40s %5d' % (k[0], k[1], v))
    for k, v in sorted(by_action.items(), key=str):
        print('  action  %-4s %-20s %-12s %5d' % (k[0], k[1], k[2], v))
    for k, v in sorted(by_hold.items(), key=str):
        print('  hold    %-12s %-60s %5d' % (k[0], k[1][:60], v))
    print('plan written to', fn)

    metrics = [('port_lifecycle_run_timestamp_seconds', {'mode': 'apply' if a.apply else 'dryrun'}, int(now.timestamp()), 'Start of the last run'),
               ('port_lifecycle_run_success', {'mode': 'apply' if a.apply else 'dryrun'}, int(all(ok.values())), '1 when every source and lookup worked')]
    metrics += [('port_lifecycle_source_ok', {'source': k}, int(v), 'Source pulled cleanly in the last run') for k, v in sorted(ok.items())]
    metrics += [('port_lifecycle_planned', {'direction': k[0], 'action': k[1]}, v, 'Actions planned in the last run')
                for k, v in sorted(C((d['direction'], act['action']) for d in decisions for act in d['actions']).items())]
    metrics += [('port_lifecycle_deferred_cap', {'direction': kind}, sum(1 for d in decisions if d.get('deferred') and (d['direction'] == 'in') == (kind == 'in')),
                 'Numbers left for the next run by the per-run cap') for kind in ('in', 'out')]
    metrics += [('port_lifecycle_held', {'direction': k[0], 'reason': k[1][:60]}, v, 'Numbers held (no action) by reason') for k, v in sorted(by_hold.items())]
    metrics += [('port_lifecycle_action_results', {'action': k[0], 'result': k[1]}, v, 'Action results in the last run') for k, v in sorted(results.items())]
    review = review_list(decisions, state.get('review'), now)
    metrics.append(('port_lifecycle_review_open', {}, len(review), 'Port-out numbers held for a person (state review list)'))
    metrics.append(('port_lifecycle_pending_stuck', {}, sum(1 for p in pending.values() if p.get('stuck')),
                    'Port-in numbers still not routed at Endstream after %d tries' % MAX_TRIES))
    write_prom(a.prom, metrics)

    if a.apply:
        evs = src.get('events') or []
        new_state = {
            'event_cursor': max([e.get('received') or '' for e in evs] + [state.get('event_cursor') or '']) if ok.get('events') else state.get('event_cursor'),
            'inventory': sorted(inv) if inv is not None else state.get('inventory'),
            'ns': {n: [r['from'], r['status']] for n, r in ns.items()} if ok.get('ns') else state.get('ns'),
            'ported_complete': sorted(n for n, dn in (src.get('ported') or {}).items() if dn) if ok.get('ported') else state.get('ported_complete'),
            'routed': sorted(routed_set(src)) if ok.get('rules') and ok.get('pbx') else state.get('routed'),
            'wt': sorted(((src.get('pbx') or {}).get('wt') or {})) if ok.get('pbx') else state.get('wt'),
            'pending': pending, 'carry': carry_over(decisions, cand, state.get('carry'), now),
            'review': review, 'last_run': run_id,
        }
        atomic_json(state_path, new_state)
    return 0 if all(ok.values()) else 2


if __name__ == '__main__':
    sys.exit(main())
