#!/usr/bin/env python3
"""Fixed queries and actions port_lifecycle.py runs on other hosts. Prints one JSON document.

Three ways to run it:
  python3 -I port_lifecycle_remote.py VERB ARGS...          on the host itself (the run host)
  ssh HOST python3 -I - VERB ARGS... < port_lifecycle_remote.py   from a workstation with a root shell
  forced command in authorized_keys (the scheduled job's key):
    command="/usr/local/lib/port-lifecycle/port_lifecycle_remote.py --allow VERB,VERB",from="..." ssh-ed25519 ...
    SSH_ORIGINAL_COMMAND is then "VERB ARGS..." and only the allowed verbs run.

Verbs (all read-only unless marked):
  acceleratenetworks.com  events SINCE | inventory | npac TN,TN,... | ns | ported
  lcr                     rules
  sfo / sfo2              dest | wt | sms-register TN DOMAIN (writes) | sms-remove TN (writes)
  sms.callpipe.com        msg DAYS | backup TN,TN,... (writes a backup file) |
                          endstream show|enable|unroute TN,TN,... (enable/unroute write at Endstream)

Credentials are read on the host that holds them and never printed. Webhook events are reduced to a
whitelist of fields: PreOrder payloads carry customer PINs and addresses.
"""
import glob
import json
import os
import re
import shlex
import subprocess
import sys
import time
import urllib.parse
import urllib.request

TN = re.compile(r'^\d{10}$')
DOMAIN = re.compile(r'^[a-z0-9.-]+\.callpipe\.com$', re.I)
ISO = re.compile(r'^[0-9T:.+\-Z ]{10,40}$')

SPOOL = '/var/lib/portcontrol-hooks'
MESSAGING_DB = 'file:/root/.local/share/Messaging.db?mode=ro'
PBX_HELPER = '/usr/local/lib/pbx_sms.php'
ENDSTREAM = '/usr/local/lib/endstream_sms.py'
ENDSTREAM_LOG = '/root/sms-registration-backups/endstream-unroute.jsonl'
BACKUP_DIR = '/root/sms-registration-backups'


def read_env(path):
    out = {}
    try:
        with open(path, encoding='utf-8') as f:
            lines = f.read().splitlines()
    except OSError:
        return out
    for line in lines:
        m = re.match(r'\s*(?:export\s+)?([A-Za-z0-9_]+)=(.*)$', line)
        if m:
            v = m.group(2).strip()
            try:
                v = shlex.split(v)[0] if v else ''
            except ValueError:
                pass
            out[m.group(1)] = v
    return out


def conn_setting(name, envs, appsettings):
    for path in envs:
        v = read_env(path).get('ConnectionStrings__' + name)
        if v:
            return v
    for path in appsettings:
        try:
            with open(path, encoding='utf-8-sig') as f:
                v = (json.load(f).get('ConnectionStrings') or {}).get(name)
        except (OSError, ValueError):
            continue
        if v:
            return v
    return ''


def tns(arg):
    out = [x for x in (arg or '').split(',') if x]
    if not out or not all(TN.match(x) for x in out):
        raise SystemExit('want comma-separated 10-digit numbers')
    return out


# ---------------------------------------------------------------- acceleratenetworks.com

NS_ENV = ('/etc/numbersearch/ingest.env', '/etc/numbersearch/mvc.env')
NS_APPSETTINGS = ('/var/www/NumberSearch.Ingest/appsettings.json', '/var/www/NumberSearch.Mvc/appsettings.json')


def pc_token():
    keys = ('PortControlUsername', 'PortControlPassword', 'PortControlClientId', 'PortControlClientSecret')
    c = {k: conn_setting(k, NS_ENV, NS_APPSETTINGS) for k in keys}
    if not all(c.values()):
        raise SystemExit('no porting.com login on this host')
    data = urllib.parse.urlencode(dict(username=c['PortControlUsername'], password=c['PortControlPassword'],
                                       client_id=c['PortControlClientId'], client_secret=c['PortControlClientSecret'],
                                       grant_type='password', scope='portcontrol.web.api.prd')).encode()
    with urllib.request.urlopen('https://auth.porting.com/connect/token', data, timeout=30) as r:
        return json.load(r)['access_token']


def pc_get(tok, path):
    req = urllib.request.Request('https://api.porting.com' + path,
                                 headers={'Authorization': 'Bearer ' + tok, 'X-PortControl-Tenant': '147L'})
    with urllib.request.urlopen(req, timeout=90) as r:
        return json.loads(r.read())


def v_events(since):
    if not ISO.match(since or ''):
        raise SystemExit('bad since')
    out = []
    for fn in sorted(glob.glob(SPOOL + '/*.jsonl')):
        if os.path.basename(fn)[:10] < since[:10]:
            continue
        with open(fn, encoding='utf-8') as f:
            for line in f:
                try:
                    e = json.loads(line)
                except ValueError:
                    continue
                rec = e.get('received') or ''
                if rec <= since:
                    continue
                j = e.get('json') or {}
                if j.get('Type') != 'Order' or j.get('Action') != 'SvActivate':
                    continue
                p = j.get('Payload') or {}
                out.append({'received': rec, 'action': j.get('Action'), 'status': p.get('Status'), 'success': j.get('Success'),
                            'old': p.get('OldSpId'), 'new': p.get('NewSpId'), 'start': p.get('StartTn'), 'stop': p.get('StopTn'),
                            'order': p.get('OrderId'), 'ts': j.get('Timestamp')})
    return out


def v_inventory():
    tok = pc_token()
    rows, total = [], None
    for pg in range(1, 400):
        j = pc_get(tok, '/api/inventory/getnumbersbyspid?pageNumber=%d&pageSize=100' % pg)
        if total is None:
            total = j.get('totalRows')
        r = j.get('rows') or j.get('data') or []
        if not r:
            break
        rows += r
        time.sleep(0.2)
    keep = ('phoneNumber', 'spId', 'status', 'lrn', 'activityDate')
    return {'total': total, 'fetched': len(rows), 'rows': [{k: x.get(k) for k in keep} for x in rows]}


def v_npac(arg):
    tok = pc_token()
    out = {}
    for tn in tns(arg):
        try:
            j = pc_get(tok, '/api/number/%s' % tn)
            out[tn] = {k: j.get(k) for k in ('spId', 'status', 'lrn', 'type', 'originalSpId')}
            h = pc_get(tok, '/api/number/%s/history' % tn)
            # subscription versions of this number only (not its block / NPA-NXX), oldest first
            out[tn]['sv'] = [[x.get('activity'), x.get('spId'), (x.get('activityDate') or '')[:19]]
                             for x in h if len(x.get('phoneNumber') or '') == 10]
        except Exception as e:  # noqa: BLE001
            out[tn] = {'error': str(e)[:120]}
        time.sleep(0.15)
    return out


def ns_psql(sql):
    cs = conn_setting('PostgresqlProd', ('/etc/numbersearch/ingest.env',), ('/var/www/NumberSearch.Ingest/appsettings.json',))
    parts = dict(p.split('=', 1) for p in cs.split(';') if '=' in p)
    env = dict(os.environ, PGPASSWORD=parts.get('Password', ''), PGPORT=parts.get('Port', '5432'))
    if parts.get('Ssl Mode'):
        env['PGSSLMODE'] = parts['Ssl Mode'].lower()
    r = subprocess.run(['psql', '-h', parts.get('Server', 'localhost'), '-U', parts.get('User Id', parts.get('Username', 'numberSearch')),
                        '-d', parts.get('Database', 'numberSearch'), '-X', '-A', '-F', '|', '-t', '-v', 'ON_ERROR_STOP=1', '-c', sql],
                       env=env, capture_output=True, text=True, timeout=300, cwd='/tmp')
    if r.returncode:
        raise SystemExit('psql failed: ' + r.stderr.strip()[-200:])
    return [line.split('|') for line in r.stdout.splitlines() if line]


def v_ns():
    return ns_psql('select "DialedNumber","IngestedFrom","Status",coalesce("SPID",\'\'),coalesce("Notes",\'\'),'
                   'coalesce("SMSRoute",\'\') from "OwnedPhoneNumbers"')


def v_ported():
    return ns_psql('select "PortedDialedNumber",coalesce("RequestStatus",\'\'),coalesce("Completed",false) from "PortedPhoneNumbers"')


# ---------------------------------------------------------------- lcr

def v_rules():
    r = subprocess.run(['mysql', '-N', '-B', 'kamailio', '-e', 'select prefix, gwlist from dr_rules where groupid=9000'],
                       capture_output=True, text=True, timeout=120)
    if r.returncode:
        raise SystemExit('mysql failed: ' + r.stderr.strip()[-200:])
    return [line.split('\t') for line in r.stdout.splitlines() if line]


# ---------------------------------------------------------------- sfo / sfo2

def fusionpbx(sql):
    r = subprocess.run(['runuser', '-u', 'postgres', '--', 'psql', 'fusionpbx', '-X', '-A', '-t', '-F', '|', '-c', sql],
                       capture_output=True, text=True, timeout=120, cwd='/tmp')
    if r.returncode:
        raise SystemExit('psql failed: ' + r.stderr.strip()[-200:])
    return [line.split('|') for line in r.stdout.splitlines() if line]


def v_dest():
    return fusionpbx("select regexp_replace(destination_number,'^\\+?1',''), coalesce(d.domain_name,''), destination_enabled, "
                     "coalesce(destination_description,''), coalesce(d.domain_enabled::text,'') from v_destinations v "
                     "left join v_domains d using (domain_uuid) where destination_type='inbound'")


def v_wt():
    return fusionpbx("select regexp_replace(w.phone_number,'^\\+?1',''), coalesce(d.domain_name,''), "
                     "coalesce(d.domain_enabled::text,'') from webtexting_destinations w left join v_domains d using (domain_uuid)")


def pbx_helper(*args):
    r = subprocess.run(['runuser', '-u', 'www-data', '--', 'php', PBX_HELPER] + list(args),
                       capture_output=True, text=True, timeout=120, cwd='/tmp')
    last = r.stdout.strip().splitlines()[-1] if r.stdout.strip() else '{}'
    try:
        return json.loads(last)
    except ValueError:
        return {'ok': False, 'error': last[:200]}


def v_sms_register(tn, domain):
    if not TN.match(tn or '') or not DOMAIN.match(domain or ''):
        raise SystemExit('bad number or domain')
    return pbx_helper('register', tn, domain)


def v_sms_remove(tn):
    if not TN.match(tn or ''):
        raise SystemExit('bad number')
    return pbx_helper('remove', tn)


# ---------------------------------------------------------------- sms.callpipe.com

def v_msg(days):
    import datetime
    import sqlite3
    days = int(days)
    c = sqlite3.connect(MESSAGING_DB, uri=True)
    reg = {}
    for a, u, up, st, d in c.execute('select AsDialed,CallbackUrl,RegisteredUpstream,UpstreamStatusDescription,DateRegistered '
                                     'from ClientRegistrations'):
        n = re.sub(r'\D', '', a or '')[-10:]
        reg[n] = {'callback': u or '', 'upstream': bool(up), 'status': (st or '')[:60], 'registered_at': d or ''}
    cut = (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(days=days)).strftime('%Y-%m-%d')
    out = {}
    for f, d in c.execute('select "From",DateReceivedUTC from Messages where MessageSource=1 and DateReceivedUTC >= ?', (cut,)):
        n = re.sub(r'\D', '', f or '')[-10:]
        if d > out.get(n, ''):
            out[n] = d
    c.close()
    return {'reg': reg, 'last_out': out}


def v_backup(arg):
    import sqlite3
    nums = set(tns(arg))
    c = sqlite3.connect(MESSAGING_DB, uri=True)
    c.row_factory = sqlite3.Row
    rows = [dict(r) for r in c.execute('select * from ClientRegistrations') if r['AsDialed'][-10:] in nums]
    c.close()
    os.makedirs(BACKUP_DIR, mode=0o700, exist_ok=True)
    fn = '%s/port-out-%s.json' % (BACKUP_DIR, time.strftime('%Y%m%dT%H%M%SZ', time.gmtime()))
    fd = os.open(fn, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    os.write(fd, json.dumps(rows).encode())
    os.close(fd)
    return {'file': fn, 'rows': len(rows)}


def v_endstream(verb, arg):
    if verb not in ('show', 'enable', 'unroute'):
        raise SystemExit('bad endstream verb')
    r = subprocess.run(['python3', '-I', ENDSTREAM, verb] + tns(arg), capture_output=True, text=True, timeout=3600)
    lines = [ln for ln in r.stdout.splitlines() if ln.strip()]
    if verb != 'show' and lines:
        os.makedirs(BACKUP_DIR, mode=0o700, exist_ok=True)
        with open(ENDSTREAM_LOG, 'a') as f:
            f.write('\n'.join(lines) + '\n')
    out = []
    for ln in lines:
        try:
            out.append(json.loads(ln))
        except ValueError:
            pass
    return out


VERBS = {
    'events': (v_events, 1), 'inventory': (v_inventory, 0), 'npac': (v_npac, 1), 'ns': (v_ns, 0), 'ported': (v_ported, 0),
    'rules': (v_rules, 0), 'dest': (v_dest, 0), 'wt': (v_wt, 0), 'sms-register': (v_sms_register, 2),
    'sms-remove': (v_sms_remove, 1), 'msg': (v_msg, 1), 'backup': (v_backup, 1), 'endstream': (v_endstream, 2),
}


def main(argv):
    allow = None
    if len(argv) >= 2 and argv[0] == '--allow':
        allow = set(argv[1].split(','))
        argv = shlex.split(os.environ.get('SSH_ORIGINAL_COMMAND', ''))
    if not argv or argv[0] not in VERBS or (allow is not None and argv[0] not in allow):
        print(json.dumps({'error': 'verb not allowed'}))
        return 2
    fn, nargs = VERBS[argv[0]]
    if len(argv) - 1 != nargs:
        print(json.dumps({'error': 'want %d arguments' % nargs}))
        return 2
    print(json.dumps(fn(*argv[1:])))
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
