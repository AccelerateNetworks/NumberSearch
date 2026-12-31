#!/usr/bin/env python3
"""Show or remove a number's SMS routing at Endstream (FirstPointCom DIDManagement SOAP).

Runs on sms.callpipe.com and reads the Endstream login from the Messaging app's
environment file (/etc/numbersearch/messaging.env, falling back to appsettings.json),
so the credentials never leave that host.

  endstream_sms.py show    <10digit> [...]   LongCodeShowRouting (read only)
  endstream_sms.py unroute <10digit> [...]   DIDUnrouteSMS, after reading the current route
  endstream_sms.py enable  <10digit> [...]   DIDSMSEnable + DIDRouteSMSToEPIDBasic (EPID 265), then
                                             reads the route again; the same steps /client/register
                                             runs, without creating a gateway registration

Prints one JSON line per number. unroute and enable lines carry the route they replaced.
A number already routed to EPID 265 is left alone by enable.
"""
import json
import re
import shlex
import sys
import time
import urllib.request
from xml.sax.saxutils import escape
import xml.etree.ElementTree as ET

URL = 'http://api.1pcom.net/ws2/DIDManagement.asmx'
NS = 'https://api.1pcom.net/'
SETTINGS = '/var/www/NumberSearch.Messaging/appsettings.json'
ENV_FILE = '/etc/numbersearch/messaging.env'
EPID = 265


def read_env(path):
    """KEY=value lines of a systemd EnvironmentFile; values may be quoted."""
    out = {}
    try:
        lines = open(path, encoding='utf-8').read().splitlines()
    except OSError:
        return out
    for line in lines:
        m = re.match(r'\s*(?:export\s+)?([A-Za-z0-9_]+)=(.*)$', line)
        if not m:
            continue
        v = m.group(2).strip()
        try:
            v = shlex.split(v)[0] if v else ''
        except ValueError:
            pass
        out[m.group(1)] = v
    return out


def creds():
    env = read_env(ENV_FILE)
    user, pw = env.get('ConnectionStrings__PComNetUsername', ''), env.get('ConnectionStrings__PComNetPassword', '')
    if not (user and pw):
        cs = json.load(open(SETTINGS, encoding='utf-8-sig'))['ConnectionStrings']
        user, pw = cs.get('PComNetUsername', ''), cs.get('PComNetPassword', '')
    if not (user and pw):
        raise RuntimeError('no Endstream login in %s or %s' % (ENV_FILE, SETTINGS))
    return user, pw


def routed_to_us(route):
    """LongCodeShowRouting result says the number's texts go to our EPID."""
    q = (route or {}).get('QueryResult') or {}
    return str(q.get('code')) == '0' and str((route or {}).get('epid')) == str(EPID)


def call(op, args):
    user, pw = creds()
    body = ''.join('<%s>%s</%s>' % (k, escape(str(v)), k) for k, v in args)
    env = ('<?xml version="1.0" encoding="utf-8"?>'
           '<soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/"><soap:Body>'
           '<%s xmlns="%s"><Auth><Username>%s</Username><Password>%s</Password></Auth>%s</%s>'
           '</soap:Body></soap:Envelope>') % (op, NS, escape(user), escape(pw), body, op)
    req = urllib.request.Request(URL, env.encode(), {'Content-Type': 'text/xml; charset=utf-8',
                                                    'SOAPAction': '"%s%s"' % (NS, op)})
    xml = urllib.request.urlopen(req, timeout=60).read()
    res = ET.fromstring(xml).find('.//{%s}%sResult' % (NS, op))
    out = {}
    for el in (res if res is not None else []):
        tag = el.tag.split('}')[1]
        if len(el):
            out[tag] = {c.tag.split('}')[1]: c.text for c in el}
        else:
            out[tag] = el.text
    return out


def main():
    if len(sys.argv) < 3 or sys.argv[1] not in ('show', 'unroute', 'enable'):
        sys.exit(__doc__)
    for n in sys.argv[2:]:
        if not re.fullmatch(r'\d{10}', n):
            print(json.dumps({'number': n, 'ok': False, 'error': 'want 10 digits'}))
            continue
        try:
            before = call('LongCodeShowRouting', [('LongCode', '1' + n)])
            line = {'number': n, 'route': before}
            line['routed'] = routed_to_us(before)
            if sys.argv[1] == 'unroute':
                line['unroute'] = call('DIDUnrouteSMS', [('DID', '1' + n)])
                line['ok'] = str(line['unroute'].get('code')) == '0'
            elif sys.argv[1] == 'enable':
                if line['routed']:
                    line['ok'] = True
                    line['note'] = 'already routed'
                else:
                    line['enable'] = call('DIDSMSEnable', [('DID', '1' + n)])
                    line['setroute'] = call('DIDRouteSMSToEPIDBasic', [('DID', '1' + n), ('EPID', EPID)])
                    line['after'] = call('LongCodeShowRouting', [('LongCode', '1' + n)])
                    line['routed'] = routed_to_us(line['after'])
                    # Endstream often needs a few tries minutes apart ("Longcode not assigned" ->
                    # "No Routing Found" -> routed): not routed yet is pending, not a failure.
                    line['ok'] = True
                    line['pending'] = not line['routed']
            else:
                line['ok'] = True
        except Exception as e:
            line = {'number': n, 'ok': False, 'error': str(e)[:200]}
        print(json.dumps(line), flush=True)
        time.sleep(0.2)


if __name__ == '__main__':
    main()
