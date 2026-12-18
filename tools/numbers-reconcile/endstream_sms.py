#!/usr/bin/env python3
"""Show or remove a number's SMS routing at Endstream (FirstPointCom DIDManagement SOAP).

Runs on sms.callpipe.com and reads the Endstream login from the Messaging app's
appsettings.json there, so the credentials never leave that host.

  endstream_sms.py show    <10digit> [...]   LongCodeShowRouting (read only)
  endstream_sms.py unroute <10digit> [...]   DIDUnrouteSMS, after reading the current route

Prints one JSON line per number. The unroute line carries the route it replaced.
"""
import json
import re
import sys
import urllib.request
from xml.sax.saxutils import escape
import xml.etree.ElementTree as ET

URL = 'http://api.1pcom.net/ws2/DIDManagement.asmx'
NS = 'https://api.1pcom.net/'
SETTINGS = '/var/www/NumberSearch.Messaging/appsettings.json'


def creds():
    cs = json.load(open(SETTINGS, encoding='utf-8-sig'))['ConnectionStrings']
    return cs['PComNetUsername'], cs['PComNetPassword']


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
    if len(sys.argv) < 3 or sys.argv[1] not in ('show', 'unroute'):
        sys.exit(__doc__)
    for n in sys.argv[2:]:
        if not re.fullmatch(r'\d{10}', n):
            print(json.dumps({'number': n, 'ok': False, 'error': 'want 10 digits'}))
            continue
        try:
            before = call('LongCodeShowRouting', [('LongCode', '1' + n)])
            line = {'number': n, 'route': before}
            if sys.argv[1] == 'unroute':
                line['unroute'] = call('DIDUnrouteSMS', [('DID', '1' + n)])
                line['ok'] = str(line['unroute'].get('code')) == '0'
            else:
                line['ok'] = True
        except Exception as e:
            line = {'number': n, 'ok': False, 'error': str(e)[:200]}
        print(json.dumps(line), flush=True)


if __name__ == '__main__':
    main()
