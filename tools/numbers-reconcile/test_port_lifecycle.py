#!/usr/bin/env python3
"""Unit tests for port_lifecycle.py planning (no network): python3 -m unittest test_port_lifecycle"""
import datetime
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import port_lifecycle as P  # noqa: E402

NOW = datetime.datetime(2026, 12, 30, 20, 0, tzinfo=datetime.timezone.utc)
ALL_OK = {k: True for k in ('events', 'inventory', 'ns', 'ported', 'msg', 'rules', 'pbx', 'npac', 'endstream')}

A = '2065550101'   # ported in, customer with web texting
B = '2065550102'   # ported in, routed, no web texting
C = '2065550103'   # ported in, spare
D = '4255550104'   # ported out of 147L
E = '5095550105'   # left BulkVS for 147L (mass port)
F = '5035550106'   # left BulkVS, NPAC still the SPID it had with us


def ev(action, old, new, tn, status=None, success=False, stop=None):
    return {'received': '2026-12-30T07:00:37+00:00', 'action': action, 'status': status, 'success': success,
            'old': old, 'new': new, 'start': tn, 'stop': stop or tn, 'order': None}


def src(**kw):
    s = {
        'events': [],
        'inventory': {'total': 0, 'fetched': 0, 'rows': []},
        'ns': {}, 'ported': {}, 'msg': {'reg': {}, 'last_out': {}}, 'rules': {},
        'pbx': {'dest': {}, 'wt': {}},
    }
    s.update(kw)
    return s


def inv(*tns):
    rows = [{'phoneNumber': t, 'spId': '147L', 'status': 'Active'} for t in tns]
    return {'total': len(rows), 'fetched': len(rows), 'rows': rows}


def reg(cb='https://x.sip.callpipe.com/app/webtexting/inbound-hook.php?provider=accelerate-networks', up=True):
    return {'callback': cb, 'upstream': up, 'status': 'Routed OK!', 'registered_at': '2026-12-01'}


ROUTED = {'routed': True, 'code': '0', 'text': 'Routed OK!', 'epid': '265', 'error': None}
NOT_ROUTED = {'routed': False, 'code': '-2', 'text': 'Longcode not assigned to that account', 'epid': '0', 'error': None}


def plan(s, npac=None, upstream=None, ok=None, state=None, backlog=False):
    ok = dict(ok or ALL_OK)
    i = P.inventory_map(s['inventory'])
    cand = P.candidates(s, ok, state or {}, backlog=backlog)
    spids = P.upstream_spids(s.get("ns"))
    return {n: P.decide(n, cand[n], s, ok, i, npac or {}, upstream or {}, state or {}, NOW, spids) for n in cand}


class Events(unittest.TestCase):
    def test_npac_notice_with_success_false_is_a_port_in(self):
        self.assertEqual(P.event_direction(ev('SvActivate', '979E', '147L', E, status='Active', success=False)), 'in')

    def test_api_activation_with_success_true_is_a_port_in(self):
        self.assertEqual(P.event_direction(ev('SvActivate', '392A', '147L', A, success=True)), 'in')

    def test_port_out_direction(self):
        self.assertEqual(P.event_direction(ev('SvActivate', '147L', '6529', D, status='Active')), 'out')

    def test_pending_create_cancel_conflict_never_trigger(self):
        s = src(events=[ev('SvCreate', '505B', '147L', A, status='Pending'), ev('SvCancel', '979E', '147L', B),
                        ev('SvConflict', '392A', '147L', C), ev('SvModify', '147L', '147L', D)])
        self.assertEqual(P.candidates(s, ALL_OK, {}), {})

    def test_sinch_pending_batch_yields_no_actions(self):
        events = [ev('SvCreate', '505B', '147L', '%010d' % (2065560000 + i), status='Pending') for i in range(2788)]
        self.assertEqual(plan(src(events=events)), {})

    def test_range_expansion_and_limit(self):
        self.assertEqual(P.expand('2065550100', '2065550102'), ['2065550100', '2065550101', '2065550102'])
        self.assertEqual(P.expand('2065550000', '2065559999'), [])
        self.assertEqual(P.expand(None, None), [])


class Inventory(unittest.TestCase):
    def test_incomplete_pull_is_none(self):
        self.assertIsNone(P.inventory_map({'total': 5047, 'fetched': 4900, 'rows': []}))
        self.assertIsNone(P.inventory_map(None))

    def test_inventory_diff_triggers(self):
        s = src(inventory=inv(A, B))
        c = P.candidates(s, ALL_OK, {'inventory': [B, D]})
        self.assertEqual(c[A]['in'], ['inventory new on 147L'])
        self.assertEqual(c[D]['out'], ['inventory gone from 147L'])
        self.assertNotIn(B, c)

    def test_no_previous_snapshot_means_no_diff(self):
        self.assertEqual(P.candidates(src(inventory=inv(A)), ALL_OK, {}), {})


class PortIn(unittest.TestCase):
    def base(self, **kw):
        return src(events=[ev('SvActivate', '979E', '147L', t, status='Active') for t in (A, B, C)],
                   inventory=inv(A, B, C), rules={A: 'sfo', B: 'sfo2'},
                   pbx={'dest': {A: {'pbx': 'sfo', 'domain': 'x.sip.callpipe.com', 'live': True}},
                        'wt': {A: {'pbx': 'sfo', 'domain': 'x.sip.callpipe.com', 'domain_enabled': True}}}, **kw)

    def test_webtexting_number_without_registration_is_registered_with_its_domain(self):
        d = plan(self.base(), upstream={A: NOT_ROUTED, B: ROUTED})[A]
        self.assertEqual([x['action'] for x in d['actions']], ['register'])
        self.assertEqual(d['actions'][0]['domain'], 'x.sip.callpipe.com')
        self.assertEqual(d['actions'][0]['pbx'], 'sfo')

    def test_webtexting_number_already_right_is_left_alone(self):
        s = self.base(msg={'reg': {A: reg()}, 'last_out': {}})
        d = plan(s, upstream={A: ROUTED})[A]
        self.assertEqual(d['actions'], [])
        self.assertTrue(d['hold'].startswith('ok'))

    def test_registered_but_route_lost_in_port_is_reregistered(self):
        s = self.base(msg={'reg': {A: reg()}, 'last_out': {}})
        d = plan(s, upstream={A: NOT_ROUTED})[A]
        self.assertEqual([x['action'] for x in d['actions']], ['register'])

    def test_routed_without_webtexting_only_enables_upstream(self):
        d = plan(self.base(), upstream={B: NOT_ROUTED})[B]
        self.assertEqual([x['action'] for x in d['actions']], ['enable_upstream'])

    def test_routed_without_webtexting_already_routed_is_ok(self):
        d = plan(self.base(), upstream={B: ROUTED})[B]
        self.assertEqual(d['actions'], [])

    def test_spare_gets_nothing(self):
        d = plan(self.base(), upstream={})[C]
        self.assertEqual(d['actions'], [])
        self.assertTrue(d['hold'].startswith('spare'))

    def test_unknown_route_holds(self):
        d = plan(self.base(), upstream={})[B]
        self.assertEqual(d['actions'], [])
        self.assertIn('Endstream route unknown', d['hold'])

    def test_tollfree_skipped(self):
        tf = '8885550100'
        s = src(events=[ev('SvActivate', '979E', '147L', tf, status='Active')], inventory=inv(tf), rules={tf: 'sfo'})
        self.assertEqual(plan(s, upstream={tf: NOT_ROUTED})[tf]['hold'], 'toll-free')

    def test_offnet_note_skipped(self):
        s = self.base(ns={B: {'from': 'PortControl', 'status': 'Active', 'spid': '147L', 'notes': 'texts via Twilio', 'sms_route': ''}})
        self.assertIn('off-net', plan(s, upstream={B: NOT_ROUTED})[B]['hold'])

    def test_bulkvs_newly_active_routed_by_destination(self):
        n = '2535550107'
        s = src(ns={n: {'from': 'BulkVS', 'status': 'Active', 'spid': '505B', 'notes': '', 'sms_route': ''}},
                pbx={'dest': {n: {'pbx': 'sfo', 'domain': 'y.sip.callpipe.com', 'live': True}}, 'wt': {}})
        state = {'ns': {n: ['BulkVS', 'Porting In']}}
        d = plan(s, upstream={n: NOT_ROUTED}, state=state)[n]
        self.assertEqual([x['action'] for x in d['actions']], ['enable_upstream'])


class PortOut(unittest.TestCase):
    def base(self, **kw):
        s = src(events=[ev('SvActivate', '147L', '6529', D, status='Active')], inventory=inv(A),
                msg={'reg': {D: reg('https://callpipe.com/app/webtexting/inbound-hook.php')}, 'last_out': {}})
        s.update(kw)
        return s

    NPAC_GONE = {D: {'spId': '6529', 'status': 'Active',
                     'sv': [['new', '147L', '2026-04-21T04:00:00'], ['new', '6529', '2026-12-19T08:00:49']]}}

    def test_confirmed_port_out_removes_and_unroutes(self):
        d = plan(self.base(), npac=self.NPAC_GONE, upstream={D: ROUTED})[D]
        self.assertEqual([x['action'] for x in d['actions']], ['remove_registration', 'unroute_upstream'])
        self.assertTrue(any(e.startswith('NPAC history: 147L -> 6529') for e in d['evidence']))

    def test_not_routed_upstream_only_removes_registration(self):
        d = plan(self.base(), npac=self.NPAC_GONE, upstream={D: NOT_ROUTED})[D]
        self.assertEqual([x['action'] for x in d['actions']], ['remove_registration'])

    def test_unregistered_but_routed_only_unroutes(self):
        d = plan(self.base(msg={'reg': {}, 'last_out': {}}), npac=self.NPAC_GONE, upstream={D: ROUTED})[D]
        self.assertEqual([x['action'] for x in d['actions']], ['unroute_upstream'])

    def test_npac_lookup_missing_holds(self):
        d = plan(self.base(), npac={}, upstream={D: ROUTED})[D]
        self.assertEqual(d['actions'], [])
        self.assertIn('NPAC lookup', d['hold'])

    def test_npac_still_ours_is_not_a_port_out(self):
        d = plan(self.base(), npac={D: {'spId': '147L', 'status': 'Active'}}, upstream={D: ROUTED})[D]
        self.assertEqual(d['actions'], [])

    def test_pooled_on_147l_is_ours(self):
        d = plan(self.base(), npac={D: {'spId': '147L', 'status': 'Pooled', 'sv': []}}, upstream={D: ROUTED})[D]
        self.assertEqual(d['actions'], [])
        self.assertEqual(d['direction'], 'out-but-ours')

    def test_webtexting_destination_holds(self):
        s = self.base(pbx={'dest': {}, 'wt': {D: {'pbx': 'sfo', 'domain': 'z.sip.callpipe.com', 'domain_enabled': True}}})
        d = plan(s, npac=self.NPAC_GONE, upstream={D: ROUTED})[D]
        self.assertEqual(d['actions'], [])
        self.assertIn('webtexting destination', d['hold'])

    def test_recent_outbound_text_holds(self):
        s = self.base(msg={'reg': {D: reg()}, 'last_out': {D: '2026-12-28 10:00:00'}})
        d = plan(s, npac=self.NPAC_GONE, upstream={D: ROUTED})[D]
        self.assertEqual(d['actions'], [])
        self.assertIn('sent a text', d['hold'])

    def test_failed_source_fails_closed(self):
        ok = dict(ALL_OK, pbx=False)
        d = plan(self.base(), npac=self.NPAC_GONE, upstream={D: ROUTED}, ok=ok)[D]
        self.assertEqual(d['actions'], [])
        self.assertIn('fail closed', d['hold'])

    def test_incomplete_inventory_fails_closed(self):
        s = self.base(inventory={'total': 10, 'fetched': 9, 'rows': []})
        d = plan(s, npac=self.NPAC_GONE, upstream={D: ROUTED})[D]
        self.assertEqual(d['actions'], [])

    def test_left_bulkvs_for_147l_is_not_a_port_out(self):
        # the 12-30 Bandwidth mass port: BulkVS drops the number, it is ours on 147L
        s = src(inventory=inv(E), ns={E: {'from': 'BulkVS', 'status': 'Cancelled', 'spid': '979E', 'notes': '', 'sms_route': ''}},
                msg={'reg': {E: reg()}, 'last_out': {}})
        d = plan(s, npac={E: {'spId': '147L', 'status': 'Active'}}, upstream={E: ROUTED},
                 state={'ns': {E: ['BulkVS', 'Active']}, 'inventory': [E]})[E]
        self.assertEqual(d['actions'], [])
        self.assertEqual(d['direction'], 'out-but-ours')

    def test_left_bulkvs_spid_unchanged_is_ambiguous(self):
        s = src(inventory=inv(A), ns={F: {'from': 'BulkVS', 'status': 'Cancelled', 'spid': '505B', 'notes': '', 'sms_route': ''}},
                msg={'reg': {F: reg()}, 'last_out': {}})
        d = plan(s, npac={F: {'spId': '505B', 'status': 'Active'}}, upstream={F: ROUTED},
                 state={'ns': {F: ['BulkVS', 'Active']}, 'inventory': [A]})[F]
        self.assertEqual(d['actions'], [])
        self.assertIn('ambiguous', d['hold'])

    def test_moved_to_another_carrier_spid_of_ours_is_ambiguous(self):
        # 505B -> 979E: both are SPIDs BulkVS keeps our numbers on
        s = src(inventory=inv(A), ns={F: {'from': 'BulkVS', 'status': 'Cancelled', 'spid': '505B', 'notes': '', 'sms_route': ''}},
                msg={'reg': {F: reg()}, 'last_out': {}})
        d = plan(s, npac={F: {'spId': '979E', 'status': 'Active'}}, upstream={F: ROUTED},
                 state={'ns': {F: ['BulkVS', 'Active']}, 'inventory': [A]})[F]
        self.assertEqual(d['actions'], [])
        self.assertIn('SPID our carriers use', d['hold'])

    def test_147l_port_out_to_an_upstream_spid_is_held(self):
        d = plan(self.base(), npac={D: {'spId': '515J', 'status': 'Active'}}, upstream={D: ROUTED})[D]
        self.assertEqual(d['actions'], [])

    def test_left_bulkvs_without_recorded_spid_to_another_carrier_is_a_port_out(self):
        s = src(inventory=inv(A), ns={F: {'from': 'BulkVS', 'status': 'Cancelled', 'spid': '', 'notes': '', 'sms_route': ''}},
                msg={'reg': {F: reg()}, 'last_out': {}})
        npac = {F: {'spId': '6529', 'status': 'Active', 'sv': [['new', '979E', '2023'], ['new', '505B', '2024'], ['new', '6529', '2025']]}}
        d = plan(s, npac=npac, upstream={}, backlog=True)[F]
        self.assertEqual([x['action'] for x in d['actions']], ['remove_registration', 'unroute_upstream'])

    def test_native_number_without_history_is_ambiguous(self):
        # e.g. off-net numbers we only text for: NPAC shows the block holder, never an SV of ours
        s = src(inventory=inv(A), ns={F: {'from': 'FirstPointCom', 'status': 'Cancelled', 'spid': '', 'notes': '', 'sms_route': ''}},
                msg={'reg': {F: reg()}, 'last_out': {}})
        for sv in ([], [['new', '7229', '2021-11-11']], [['new', '505B', '2023'], ['delete', None, '2024']]):
            d = plan(s, npac={F: {'spId': '7229', 'status': 'Active', 'sv': sv}}, upstream={F: ROUTED}, backlog=True)[F]
            self.assertEqual(d['actions'], [], sv)
            self.assertIn('ambiguous', d['hold'])

    def test_carrier_history_without_a_carrier_row_is_ambiguous(self):
        s = src(inventory=inv(A), msg={'reg': {F: reg()}, 'last_out': {}})
        npac = {F: {'spId': '6529', 'status': 'Active', 'sv': [['new', '505B', '2024'], ['new', '6529', '2025']]}}
        d = plan(s, npac=npac, upstream={F: ROUTED}, backlog=True)[F]
        self.assertEqual(d['actions'], [])

    def test_history_through_147l_is_proof_without_a_trigger_event(self):
        s = src(inventory=inv(A), msg={'reg': {F: reg()}, 'last_out': {}})
        npac = {F: {'spId': '6529', 'status': 'Active', 'sv': [['new', '147L', '2024'], ['new', '6529', '2025']]}}
        d = plan(s, npac=npac, upstream={F: ROUTED}, backlog=True)[F]
        self.assertEqual([x['action'] for x in d['actions']], ['remove_registration', 'unroute_upstream'])

    def test_live_destination_is_noted_not_held(self):
        s = self.base(pbx={'dest': {D: {'pbx': 'sfo', 'domain': 'q.sip.callpipe.com', 'live': True}}, 'wt': {}})
        d = plan(s, npac=self.NPAC_GONE, upstream={D: ROUTED})[D]
        self.assertEqual(len(d['actions']), 2)
        self.assertTrue(any('voice still set up' in e for e in d['evidence']))

    def test_upstream_spids_include_recorded_spids_of_held_numbers(self):
        ns = {A: {'from': 'BulkVS', 'status': 'Active', 'spid': '8824'}, B: {'from': 'BulkVS', 'status': 'Cancelled', 'spid': '6529'}}
        self.assertEqual(P.upstream_spids(ns), P.UPSTREAM_SPIDS | {'8824'})

    def test_left_bulkvs_to_another_carrier_is_a_port_out(self):
        s = src(inventory=inv(A), ns={F: {'from': 'BulkVS', 'status': 'Cancelled', 'spid': '505B', 'notes': '', 'sms_route': ''}},
                msg={'reg': {F: reg()}, 'last_out': {}})
        d = plan(s, npac={F: {'spId': '6006', 'status': 'Active', 'sv': [['new', '505B', '2024'], ['new', '6006', '2026-12-29']]}}, upstream={F: ROUTED},
                 state={'ns': {F: ['BulkVS', 'Active']}, 'inventory': [A]})[F]
        self.assertEqual([x['action'] for x in d['actions']], ['remove_registration', 'unroute_upstream'])

    def test_still_listed_by_upstream_carrier_is_not_a_port_out(self):
        s = self.base(ns={D: {'from': 'BulkVS', 'status': 'Active', 'spid': '505B', 'notes': '', 'sms_route': ''}})
        d = plan(s, npac=self.NPAC_GONE, upstream={D: ROUTED})[D]
        self.assertEqual(d['actions'], [])

    def test_backlog_without_proof_is_ambiguous(self):
        s = src(inventory=inv(A), msg={'reg': {F: reg()}, 'last_out': {}})
        d = plan(s, npac={F: {'spId': '6529', 'status': 'Active'}}, upstream={F: ROUTED}, backlog=True)[F]
        self.assertEqual(d['actions'], [])
        self.assertIn('ambiguous', d['hold'])


class CapsAndState(unittest.TestCase):
    def test_out_cap_defers_the_rest_and_carries_them(self):
        tns = ['%010d' % (4255550200 + i) for i in range(30)]
        s = src(events=[ev('SvActivate', '147L', '6529', t, status='Active') for t in tns], inventory=inv(A),
                msg={'reg': {t: reg() for t in tns}, 'last_out': {}})
        npac = {t: {'spId': '6529', 'status': 'Active', 'sv': [['new', '147L', '2026'], ['new', '6529', '2026']]} for t in tns}
        ds = list(plan(s, npac=npac, upstream={t: ROUTED for t in tns}).values())
        P.apply_caps(ds, max_in=50, max_out=25)
        self.assertEqual(sum(1 for d in ds if d.get('deferred')), 5)
        cand = P.candidates(s, ALL_OK, {})
        carried = P.carry_over(ds, cand)
        self.assertEqual(len(carried), 5)
        again = P.candidates(src(inventory=inv(A)), ALL_OK, {'carry': carried, 'inventory': [A]})
        self.assertEqual(set(again), set(carried))

    def test_same_callback_ignores_query(self):
        self.assertTrue(P.same_callback('https://a.callpipe.com/app/webtexting/inbound-hook.php?provider=accelerate-networks',
                                        'https://A.callpipe.com/app/webtexting/inbound-hook.php'))
        self.assertFalse(P.same_callback('https://callpipe.com/app/webtexting/inbound-hook.php',
                                         'https://a.callpipe.com/app/webtexting/inbound-hook.php'))

    def test_prom_file_written_atomically(self):
        with tempfile.TemporaryDirectory() as d:
            fn = os.path.join(d, 'x.prom')
            P.write_prom(fn, [('port_lifecycle_held', {'reason': 'a "b"'}, 3, 'h'), ('port_lifecycle_held', {'reason': 'c'}, 1, 'h')])
            with open(fn) as f:
                txt = f.read()
            self.assertEqual(txt.count('# TYPE port_lifecycle_held gauge'), 1)
            self.assertIn("reason=\"a 'b'\"", txt)
            self.assertEqual([f for f in os.listdir(d)], ['x.prom'])


if __name__ == '__main__':
    unittest.main()
