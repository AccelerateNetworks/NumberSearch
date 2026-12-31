#!/usr/bin/env python3
"""Read-only number lifecycle reconcile report (phase 1, no actions).

Pulls, over ssh, a fresh copy of every system that knows about a phone number
and reports per number where they disagree:

  porting.com   147L inventory (NPAC view: is the number ours)   acceleratenetworks.com
  NumberSearch  OwnedPhoneNumbers (BulkVS / FirstPointCom / ...)  acceleratenetworks.com
  Messaging     ClientRegistrations (SMS/MMS registered)          sms.callpipe.com (SQLite, read-only)
  routers       dr_rules group 9000 on lcr (single writer; sbc and sbc3 replicate it)
  PBXs          inbound v_destinations on sfo and sfo2

Nothing is written anywhere. Credentials stay on the hosts that hold them;
only phone numbers and states come back.

usage: reconcile.py [--out DIR]   (writes numbers.csv, gaps.csv, summary.txt)
"""
import argparse, collections, csv, io, json, os, re, subprocess, sys, time

SPID = '147L'
GWGROUP_PBX = {'13': 'sfo', '173': 'sfo2'}     # dr_rules gwlist "#<group>" -> PBX
SSH = ['ssh', '-o', 'ConnectTimeout=15', '-o', 'BatchMode=yes']
NS_HOST = 'root@acceleratenetworks.com'

# porting.com login on acceleratenetworks.com: the Ingest service's environment file holds it since
# the 12-24 move off appsettings.json (whose values are now empty); appsettings is the fallback.
PC_TOKEN_PY = r'''
import json,sys,urllib.request,urllib.parse,re,time,shlex
def _pc_creds():
    keys=["PortControlUsername","PortControlPassword","PortControlClientId","PortControlClientSecret"]
    c={}
    for fn in ("/etc/numbersearch/ingest.env","/etc/numbersearch/mvc.env"):
        try: lines=open(fn,encoding="utf-8").read().splitlines()
        except OSError: continue
        for line in lines:
            m=re.match(r"\s*(?:export\s+)?ConnectionStrings__(PortControl\w+)=(.*)$",line)
            if m and not c.get(m.group(1)):
                v=m.group(2).strip()
                try: v=shlex.split(v)[0] if v else ""
                except ValueError: pass
                c[m.group(1)]=v
    for fn in ("/var/www/NumberSearch.Ingest/appsettings.json","/var/www/NumberSearch.Mvc/appsettings.json"):
        if all(c.get(k) for k in keys): break
        try: cs=json.load(open(fn,encoding="utf-8-sig")).get("ConnectionStrings",{})
        except (OSError,ValueError): continue
        for k in keys:
            if not c.get(k) and cs.get(k): c[k]=cs[k]
    if not all(c.get(k) for k in keys): raise SystemExit("no porting.com login on this host")
    return c
c=_pc_creds()
data=urllib.parse.urlencode(dict(username=c["PortControlUsername"],password=c["PortControlPassword"],client_id=c["PortControlClientId"],client_secret=c["PortControlClientSecret"],grant_type="password",scope="portcontrol.web.api.prd")).encode()
tok=json.load(urllib.request.urlopen("https://auth.porting.com/connect/token",data,timeout=30))["access_token"]
def pc_get(path):
    req=urllib.request.Request("https://api.porting.com"+path,headers={"Authorization":"Bearer "+tok,"X-PortControl-Tenant":"147L"})
    return json.loads(urllib.request.urlopen(req,timeout=90).read())
'''

PORTING_PY = PC_TOKEN_PY + r'''
rows=[]
for pg in range(1,200):
    j=pc_get("/api/inventory/getnumbersbyspid?pageNumber=%d&pageSize=100"%pg); r=j.get("rows") or j.get("data") or []
    if not r: break
    rows+=r; time.sleep(0.2)
keep=("phoneNumber","spId","status","lrn","state","activityDate")
print(json.dumps([{k:x.get(k) for k in keep} for x in rows if x.get("spId")=="147L"]))
'''

NS_SQL = '''select "DialedNumber","IngestedFrom","Status",coalesce("SPID",''),coalesce("SMSRoute",''),coalesce("FPBXDomainName",'') from "OwnedPhoneNumbers";'''
SMS_HOST = 'root@sms.callpipe.com'
REG_PY = r'''
import sqlite3
c=sqlite3.connect("file:/root/.local/share/Messaging.db?mode=ro",uri=True)
for a,r,s in c.execute("select AsDialed, RegisteredUpstream, substr(coalesce(UpstreamStatusDescription,''),1,60) from ClientRegistrations"):
    print("%s|%s|%s" % (a, r, (s or "").replace("|"," ").replace("\n"," ")))
'''
NS_PSQL = ('CS=$(grep -h -o "\\"PostgresqlProd\\": *\\"Server[^\\"]*\\"" /var/www/NumberSearch.Ingest/appsettings*.json | head -1); '
           'export PGPASSWORD=$(echo "$CS" | sed -E "s/.*Password=([^;]*);.*/\\1/"); '
           'H=$(echo "$CS" | sed -E "s/.*Server=([^;]*);.*/\\1/"); '
           'psql -h "$H" -U numberSearch -d numberSearch -X -A -F"|" -t')

PBX_SQL = ("select regexp_replace(destination_number,'^\\+?1',''), coalesce(d.domain_name,''), destination_enabled, "
           "coalesce(destination_description,''), coalesce(d.domain_enabled::text,'') from v_destinations v "
           "left join v_domains d using (domain_uuid) where destination_type='inbound'")


# ssh failures where the session never started, so the remote command never ran.
SSH_NOT_STARTED = ('banner exchange', 'Connection timed out', 'Connection refused', 'No route to host')


def run(cmd, stdin=None, timeout=600):
    for attempt in range(4):
        p = subprocess.run(cmd, input=stdin, capture_output=True, text=True, timeout=timeout)
        if not (cmd[0] == 'ssh' and p.returncode == 255 and any(s in p.stderr for s in SSH_NOT_STARTED)):
            break
        time.sleep(5 * (attempt + 1))
    if p.returncode != 0:
        raise RuntimeError('%s failed (%d): %s' % (' '.join(cmd[:4]), p.returncode, p.stderr.strip()[-300:]))
    return p.stdout


def truthy(v):
    return (v or '').strip().lower() in ('t', 'true', '1', 'yes')


def ten(n):
    d = re.sub(r'\D', '', n or '')
    if len(d) == 11 and d[0] == '1':
        d = d[1:]
    return d if len(d) == 10 else None


def fetch():
    src = {}
    src['porting'] = {r['phoneNumber']: r for r in json.loads(run(SSH + [NS_HOST, 'python3 -I -'], PORTING_PY))}
    ns, reg = {}, {}
    for line in run(SSH + [SMS_HOST, 'python3 -I -'], REG_PY).splitlines():
        p = line.split('|')
        n = ten(p[0]) if len(p) >= 3 else None
        if n:
            reg[n] = {'registered': truthy(p[1]), 'status': p[2]}
    for line in run(SSH + [NS_HOST, NS_PSQL], NS_SQL).splitlines():
        p = line.split('|')
        if len(p) >= 6 and ten(p[0]):
            ns[ten(p[0])] = dict(zip(('ingested_from', 'status', 'spid', 'sms_route', 'fpbx_domain'), p[1:6]))
    src['ns'], src['reg'] = ns, reg
    rules = {}
    out = run(SSH + ['root@lcr.callpipe.com', 'mysql -N -B kamailio -e "select prefix, gwlist from dr_rules where groupid=9000"'])
    for line in out.splitlines():
        prefix, _, gwlist = line.partition('\t')
        n = ten(prefix)
        if n and len(re.sub(r'\D', '', prefix)) >= 10:
            g = gwlist.strip().lstrip('#')
            rules[n] = GWGROUP_PBX.get(g, 'gw' + g)
    src['rules'] = rules
    dest = {}
    for pbx in ('sfo', 'sfo2'):
        out = run(SSH + [pbx, 'cd /tmp; sudo -u postgres psql fusionpbx -X -A -t -F"|"'], PBX_SQL)
        for line in out.splitlines():
            p = line.split('|')
            n = ten(p[0]) if p else None
            if n and len(p) >= 5:
                live = truthy(p[2]) and (p[4] == '' or truthy(p[4]))
                cur = dest.get(n)
                if cur is None or (live and not cur['live']):
                    dest[n] = {'pbx': pbx, 'domain': p[1], 'live': live, 'descr': p[3]}
    src['dest'] = dest
    return src


GAPS = [
    # code, meaning, test(row) -> bool
    ('NO_RULE', 'ours on 147L and live on a PBX, but no inbound rule: callers reach the canary',
     lambda r: r['on147L'] and r['pbx_live'] and not r['rule']),
    ('RULE_WRONG_PBX', 'inbound rule sends calls to a different PBX than the one with the destination',
     lambda r: r['rule'] and r['pbx_live'] and r['rule'] != r['pbx']),
    ('RULE_NO_DEST', 'inbound rule exists but no live destination on that PBX (call is dropped there)',
     lambda r: r['rule'] in ('sfo', 'sfo2') and not r['pbx_live']),
    ('RULE_NOT_OURS', 'inbound rule for a number not on 147L (ported out, or a carrier-delivered number)',
     lambda r: r['rule'] and not r['on147L'] and not r['ns_active']),
    ('SMS_MISSING', 'on 147L and live on a PBX, but not registered for SMS/MMS in Messaging',
     lambda r: r['pbx_live'] and r['on147L'] and not r['sms']),
    ('SMS_MISSING_OFFNET', 'off-net (BulkVS etc.) and live, not in Messaging; SMS may be set up at the carrier instead',
     lambda r: r['pbx_live'] and not r['on147L'] and r['ns_active'] and not r['sms']),
    ('SMS_ON_SPARE', 'registered for SMS/MMS but no live destination anywhere',
     lambda r: r['sms'] and not r['pbx_live']),
    ('SMS_NOT_OURS', 'registered for SMS/MMS but neither on 147L nor active in NumberSearch',
     lambda r: r['sms'] and not r['on147L'] and not r['ns_active']),
    ('DEST_NOT_OURS', 'live PBX destination for a number neither on 147L nor active in NumberSearch',
     lambda r: r['pbx_live'] and not r['on147L'] and not r['ns_active']),
    ('NS_STALE', 'on 147L but NumberSearch shows it missing or not Active (cannot sell, bill or track it)',
     lambda r: r['on147L'] and not r['ns_active']),
]


def build(src):
    allnums = set(src['porting']) | set(src['ns']) | set(src['reg']) | set(src['rules']) | set(src['dest'])
    rows = []
    for n in sorted(allnums):
        pc, ns, rg, d = src['porting'].get(n), src['ns'].get(n), src['reg'].get(n), src['dest'].get(n)
        r = {
            'number': n,
            'on147L': bool(pc and pc.get('status') == 'Active'),
            'porting_status': (pc or {}).get('status', ''),
            'lrn': (pc or {}).get('lrn', ''),
            'ns_source': (ns or {}).get('ingested_from', ''),
            'ns_status': (ns or {}).get('status', ''),
            'ns_active': bool(ns and ns.get('status') == 'Active'),
            'sms': bool(rg and rg['registered']),
            'sms_status': (rg or {}).get('status', ''),
            'rule': src['rules'].get(n, ''),
            'pbx': (d or {}).get('pbx', ''),
            'pbx_live': bool(d and d['live']),
            'domain': (d or {}).get('domain', '') or (ns or {}).get('fpbx_domain', ''),
            'descr': (d or {}).get('descr', ''),
        }
        r['gaps'] = ' '.join(code for code, _, test in GAPS if test(r))
        rows.append(r)
    return rows


def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    ap.add_argument('--out', default='.')
    ap.add_argument('--cache', help='read/write the raw pull here (JSON) to rerun the report offline')
    a = ap.parse_args()
    if a.cache and os.path.exists(a.cache):
        src = json.load(open(a.cache))
    else:
        src = fetch()
        if a.cache:
            json.dump(src, open(a.cache, 'w'))
    rows = build(src)
    os.makedirs(a.out, exist_ok=True)
    cols = list(rows[0].keys())
    with open(os.path.join(a.out, 'numbers.csv'), 'w', newline='') as f:
        w = csv.DictWriter(f, cols); w.writeheader(); w.writerows(rows)
    with open(os.path.join(a.out, 'gaps.csv'), 'w', newline='') as f:
        w = csv.DictWriter(f, cols); w.writeheader(); w.writerows(r for r in rows if r['gaps'])
    C = collections.Counter
    lines = ['Number reconcile report %s (read-only)' % time.strftime('%Y-%m-%d %H:%M %Z'), '',
             'sources: porting.com 147L active %d | NumberSearch %d (active %d) | SMS registered %d | lcr inbound rules %d | PBX destinations %d (live %d)' % (
                 sum(r['on147L'] for r in rows), len(src['ns']), sum(r['ns_active'] for r in rows),
                 sum(r['sms'] for r in rows), len(src['rules']), len(src['dest']), sum(r['pbx_live'] for r in rows)), '']
    for code, meaning, _ in GAPS:
        hit = [r for r in rows if code in r['gaps'].split()]
        lines.append('%-15s %5d  %s' % (code, len(hit), meaning))
        by = C((r['pbx'] or r['rule'] or '-') + ' ' + (r['domain'].split('.')[0] or '-') for r in hit).most_common(6)
        if hit:
            lines.append('                       top: ' + ', '.join('%s=%d' % kv for kv in by))
    open(os.path.join(a.out, 'summary.txt'), 'w').write('\n'.join(lines) + '\n')
    print('\n'.join(lines))


if __name__ == '__main__':
    main()
