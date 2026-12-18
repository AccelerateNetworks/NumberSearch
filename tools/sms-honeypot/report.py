#!/usr/bin/env python3
"""Score senders seen by the SMS honeypot (test mode: report only, nothing is blocked).

Run on acceleratenetworks.com. Reads SPOOL/*.jsonl and the manifest that
numbers-reconcile/honeypot.py writes. A sender scores higher the more distinct
honeypot numbers it reached, and texts to numbers that never had a user count
more than texts to numbers a past customer used (those can be old contacts).

  report.py [--days N] [--top N] [--json]
"""
import argparse, collections, datetime, glob, json, os, re

SPOOL = os.environ.get('HP_SPOOL', '/var/lib/sms-honeypot')


def kind(n):
    d = re.sub(r'\D', '', n or '')
    if len(d) == 11 and d[0] == '1':
        d = d[1:]
    if len(d) <= 6:
        return 'shortcode'
    if re.match(r'8(00|33|44|55|66|77|88)', d):
        return 'tollfree'
    return 'longcode'


def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    ap.add_argument('--days', type=int, default=7)
    ap.add_argument('--top', type=int, default=25)
    ap.add_argument('--json', action='store_true')
    a = ap.parse_args()
    man = json.load(open(os.path.join(SPOOL, 'numbers.json')))
    cut = (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(days=a.days)).isoformat()
    msgs, unauthed = [], 0
    for fn in sorted(glob.glob(os.path.join(SPOOL, '*.jsonl'))):
        for line in open(fn):
            r = json.loads(line)
            if r['received'] < cut:
                continue
            if not r.get('authed'):
                unauthed += 1
                continue
            msgs.append(r)
    per = collections.defaultdict(lambda: {'texts': 0, 'clean': set(), 'used': set(), 'first': None, 'last': None,
                                            'links': 0})
    for r in msgs:
        s = per[r.get('From') or '?']
        to = re.sub(r'\D', '', r.get('To') or '')[-10:]
        s['texts'] += 1
        (s['used'] if (man.get(to) or {}).get('prior') else s['clean']).add(to)
        s['links'] += bool(re.search(r'https?://|\b\w+\.(so|ly|gl|co|me|io|link)/', r.get('Content') or ''))
        s['first'] = min(filter(None, [s['first'], r['received']]))
        s['last'] = max(filter(None, [s['last'], r['received']]))
    rows = []
    for sender, s in per.items():
        score = 3 * len(s['clean']) + len(s['used']) + (1 if s['links'] else 0)
        rows.append({'sender': sender, 'kind': kind(sender), 'score': score, 'texts': s['texts'],
                     'never_used_numbers': len(s['clean']), 'past_customer_numbers': len(s['used']),
                     'texts_with_links': s['links'], 'first': s['first'][:16], 'last': s['last'][:16]})
    rows.sort(key=lambda x: (-x['score'], -x['texts']))
    if a.json:
        print(json.dumps({'texts': len(msgs), 'unauthed': unauthed, 'senders': rows[:a.top]}))
        return
    print('honeypot, last %d days: %d texts from %d senders (%d unauthenticated posts ignored), %d numbers watched'
          % (a.days, len(msgs), len(rows), unauthed, len(man)))
    print('by sender kind:', dict(collections.Counter(x['kind'] for x in rows)))
    print('%-14s %-9s %5s %5s %5s %5s %5s  %s' % ('sender', 'kind', 'score', 'texts', 'clean', 'used', 'links', 'last'))
    for x in rows[:a.top]:
        print('%-14s %-9s %5d %5d %5d %5d %5d  %s' % (x['sender'], x['kind'], x['score'], x['texts'],
              x['never_used_numbers'], x['past_customer_numbers'], x['texts_with_links'], x['last']))


if __name__ == '__main__':
    main()
