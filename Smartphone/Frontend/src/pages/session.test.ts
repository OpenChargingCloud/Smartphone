/**
 * One charging session, drawn in a document of happy-dom against a stand-in
 * smartphone: what it charged and where, Stop while it starts or charges and
 * not after, one the e-mobility provider reports with the operator's figures
 * and without what OCPI does not tell, one at a station of a roaming network
 * with its meter values and its price checked, and a session that is not
 * there said so.
 */

import { asked, leave, open, refused, until, type Asked } from '../../test/smartphone.ts';
import { endedAtLimitSession, liveLinkSession, reportedSession, session, sessionCheck, stationSession, stopLinkSession, wrongEndSession, wrongStartSession, wrongValueSession } from '../../test/charging.ts';
import type { MeterValueCheck } from '../api/client.ts';

import { strict as assert }    from 'node:assert';
import { after, describe, it } from 'node:test';

const { sessionPage } = await import('./session.ts');

after(() => leave());


let current = session();

function smartphone({ method, path }: Asked): unknown {

    if (method === 'GET' && path === `/charging/sessions/${current.id}`)
        return current;

    if (method === 'POST' && path === `/charging/sessions/${current.id}/stop`) {
        current = { ...current, status: 'stopped', endedAt: '2026-10-10T08:10:00Z', powerKW: 0, stoppedBy: 'root' };
        return current;
    }

    if (method === 'POST' && path === `/charging/sessions/${current.id}/dispute` && current.liveLink !== undefined) {
        current = { ...current, liveLink: { ...current.liveLink, dispute: { ...current.liveLink.dispute!, requestedBy: 'root', accepted: true, answer: '202 Accepted: The dispute is taken.' } } };
        return current;
    }

    if (method === 'POST' && path === `/charging/sessions/${current.id}/payment` && current.liveLink?.payment) {
        current = { ...current, liveLink: { ...current.liveLink, payment: { ...current.liveLink.payment, problem: null,
                                                                            receipt: { cameAt: '2026-10-10T08:30:00Z', holds: false, amount: 15.5, currency: 'EUR',
                                                                                       capturedAt: '2026-10-10T08:25:00Z', cost: 14, signed: true, keyId: 'k1',
                                                                                       paymentReference: 'web-payment-S1',
                                                                                       error: 'It says the page took 15.5 EUR, and the session costs 14 EUR: 1.5 EUR more.' } } } };
        return current;
    }

    if (method === 'GET' && path.startsWith('/charging/sessions/'))
        return refused(404, `There is no charging session '${path.split('/').pop()}' on this phone.`);

    return undefined;

}


describe('a charging session', () => {

    it('says where, what and how much, and stops on Stop', async () => {

        current = session();

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.btn.danger') !== null);

        assert.match(root.textContent!, /Jena Holzmarkt/);
        assert.match(root.textContent!, /DE\*SST\*E2001\*1/);
        assert.match(root.textContent!, /Type 2/);
        assert.match(root.textContent!, /Started by\s*root/);
        assert.ok(root.querySelector('progress.session-progress'));

        root.querySelector<HTMLButtonElement>('.btn.danger')!.click();

        await until(() => asked.some(one => one.method === 'POST' && one.path === `/charging/sessions/${current.id}/stop`),
                    'Stop did not ask the smartphone');
        await until(() => root.querySelector('.btn.danger') === null, 'Stop stayed after the session was over');

        assert.match(root.querySelector('.session-status')!.textContent!, /stopped/);
        assert.match(root.textContent!, /Stopped by\s*root/);

    });

    it('shows the live link of a session its operator\'s web payment page started, what came over it, and no Stop', async () => {

        current = liveLinkSession();

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.session-live-link') !== null);

        const link = root.querySelector<HTMLElement>('.session-live-link')!;

        assert.match(link.textContent!, /https:\/\/pay\.gef\.example\/liveLinks\/S1/);
        assert.match(link.textContent!, /Followed over\s*https/);
        assert.match(link.textContent!, /Signed documents\s*2/);
        assert.match(link.textContent!, /https:\/\/pay\.gef\.example\/sessions\/S1\/live/);
        assert.equal(link.querySelectorAll('ul.live-readings li').length, 2);
        assert.equal(link.querySelectorAll('ul.live-readings li.verified').length, 2, 'a reading not said to be the meter\'s');
        assert.ok(link.querySelector('.live-start.verified'), 'its start value is not said to be the meter\'s');
        assert.match(link.querySelector('.live-start')!.textContent!, /the meter's\s*Start value/);
        assert.match(link.querySelector('.live-start')!.textContent!, /meter DC-2026-001, key 95ceb48c[^]*identified by\s*web-payment-S1/);
        assert.match(link.textContent!, /Payment reference\s*web-payment-S1: every signed value is to name it/);
        assert.equal(link.querySelector('.live-wrong'), null, 'a wrong value where none is');
        assert.match(root.textContent!, /Started at the web payment page of its operator, and stopped there/);
        assert.match(root.textContent!, /1 signed value after it is the meter's as well, and fits the values before/);
        assert.equal(root.querySelector('.btn.danger'), null, 'a Stop for a session stopped at the web payment page');

    });

    it('says the phone stopped a session whose signed value after the start is a wrong one, and why', async () => {

        current = wrongValueSession();

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.live-wrong') !== null);

        const wrong = root.querySelector<HTMLElement>('.live-wrong')!;

        assert.match(wrong.textContent!, /a wrong meter value\s*After the start/);
        assert.match(wrong.textContent!, /990[.,]000 kWh/);
        assert.match(wrong.textContent!, /The meter counts backwards/);
        assert.match(wrong.querySelector('.error-box')!.textContent!, /a signed meter value after its start is a wrong one/);
        assert.match(wrong.querySelector('.error-box')!.textContent!, /stop it there/);
        assert.ok(root.querySelector('.live-start.verified'), 'its start value held');
        assert.equal(root.querySelectorAll('ul.live-readings li.refused').length, 1);
        assert.match(root.querySelector('.session-status')!.textContent!, /stopped/);
        assert.equal(root.querySelector('.btn.danger'), null, 'a Stop for a session the phone stopped');

    });

    it('says the phone stopped a session whose signed start value is a wrong one, and where to stop the station', async () => {

        current = wrongStartSession();

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.live-start') !== null);

        const start = root.querySelector<HTMLElement>('.live-start')!;

        assert.ok(start.classList.contains('refused'), start.className);
        assert.match(start.textContent!, /a wrong start value/);
        assert.match(start.textContent!, /InvalidSignature/);
        assert.match(start.querySelector('.error-box')!.textContent!, /This phone stopped the session/);
        assert.match(start.querySelector('.error-box')!.textContent!, /stop it there/);
        assert.match(root.querySelector('.session-status')!.textContent!, /stopped/);
        assert.equal(root.querySelector('.btn.danger'), null, 'a Stop for a session the phone stopped');

    });

    it('stops a session through the stop link its operator\'s web payment page gave, and shows its limit', async () => {

        current = stopLinkSession();

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.live-limits') !== null);

        assert.match(root.querySelector('.session-live-link')!.textContent!, /Stop link\s*at pay\.gef\.example/);
        assert.doesNotMatch(root.textContent!, /\/stop\b/, 'the stop link itself is shown');
        assert.match(root.querySelector('.live-limits')!.textContent!, /Limit 20 kWh\s*12[.,]5 kWh/);
        assert.ok(root.querySelector('.live-limits li.not-reached'));
        assert.match(root.querySelector('.btn.danger')!.textContent!, /Stop charging/);

        root.querySelector<HTMLButtonElement>('.btn.danger')!.click();

        await until(() => asked.some(one => one.method === 'POST' && one.path === `/charging/sessions/${current.id}/stop`),
                    'Stop did not ask the smartphone');

    });

    it('says a session ended at the limit the driver chose, and offers no Stop then', async () => {

        current = endedAtLimitSession();

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.live-ending') !== null);

        const ending = root.querySelector<HTMLElement>('.live-ending')!;

        assert.ok(ending.classList.contains('limit'), ending.className);
        assert.match(ending.textContent!, /at its limit\s*It ended at its limit of 20 kWh: 20 kWh/);
        assert.ok(root.querySelector('.live-limits li.reached'));
        assert.match(root.querySelector('.session-reported')!.textContent!, /It is over: It ended at its limit of 20 kWh/);
        assert.equal(root.querySelector('.btn.danger'), null, 'a Stop for a session that ended');

    });

    it('says the phone stopped the station of a session with a wrong value through its stop link', async () => {

        const wrong = wrongValueSession();

        current = { ...wrong, liveLink: { ...wrong.liveLink!, stopLink: 'pay.gef.example',
                                          stop: { requestedAt: '2026-10-10T08:10:06Z', requestedBy: 'this phone', accepted: true, answer: '200 OK: The station stops.' } } };

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.live-wrong') !== null);

        const box = root.querySelector<HTMLElement>('.live-wrong .error-box')!;

        assert.match(box.textContent!, /This phone stopped the station through the stop link of the web payment page/);
        assert.doesNotMatch(box.textContent!, /stop it there/);
        assert.match(root.querySelector('.session-live-link')!.textContent!, /Stop asked[^]*by this phone:\s*taken - 200 OK/);
        assert.equal(root.querySelector('.btn.danger'), null, 'a Stop for a session the phone stopped');

    });

    it('says a signed end value is a wrong one, and disputes the session again where its web payment page did not take the dispute', async () => {

        current = wrongEndSession();

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.live-dispute') !== null);

        const end      = root.querySelector<HTMLElement>('.live-end')!;
        const dispute  = root.querySelector<HTMLElement>('.live-dispute')!;

        assert.ok(end.classList.contains('refused'), end.className);
        assert.match(end.textContent!, /a wrong end value[^]*End value[^]*\(E\)[^]*not signed by the key/);
        assert.match(root.querySelector('.live-ending')!.textContent!, /a wrong end value\s*Its signed end meter value is a wrong one/);
        assert.match(dispute.textContent!, /did not take the dispute this phone sent: 409 Conflict: Nothing is disputed here\. Dispute it there\./);
        assert.match(root.querySelector('.session-live-link')!.textContent!, /Dispute link\s*at pay\.gef\.example/);
        assert.match(root.querySelector('.session-live-link')!.textContent!, /Dispute sent[^]*by this phone:\s*not taken - 409/);
        assert.match(root.querySelector('.session-reported')!.textContent!, /It is over: Its signed end meter value is a wrong one[^]*Dispute it there\./);
        assert.equal(root.querySelector('.btn.danger'), null, 'a Stop for a session that ended');

        root.querySelector<HTMLButtonElement>('.live-dispute .btn.dispute')!.click();

        await until(() => asked.some(one => one.method === 'POST' && one.path === `/charging/sessions/${current.id}/dispute`),
                    'Dispute again did not ask the smartphone');
        await until(() => root.querySelector('.live-dispute.taken') !== null, 'the dispute taken is not shown');

        assert.match(root.querySelector('.live-dispute')!.textContent!, /This phone disputed it through the dispute link of the web payment page/);
        assert.equal(root.querySelector('.live-dispute .btn.dispute'), null, 'Dispute again for a dispute the page took');

    });

    it('says the end value of a session that ended at its limit is the meter\'s, and disputes nothing', async () => {

        current = endedAtLimitSession();

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.live-end') !== null);

        assert.ok(root.querySelector('.live-end.verified'));
        assert.equal(root.querySelector('.live-dispute'), null, 'a session whose values hold is disputed');
        assert.match(root.querySelector('.session-live-link')!.textContent!, /Dispute link\s*none given: it is disputed at the page/);

    });

    it('says the phone stopped a session whose signed value names another payment, and where none was given that nothing binds its values', async () => {

        const followed = wrongValueSession();
        const link     = followed.liveLink!;
        const error    = 'It is of another session: it names "web-payment-S2" as the identification of the charging ("ID"), and the web payment page took the payment "web-payment-S1" for this session.';

        current = { ...followed, stoppedBecause: `A signed meter value after its start is a wrong one: ${error}`,
                    liveLink: { ...link, disputeBecause: `A signed meter value after its start is a wrong one: ${error}`,
                                wrong: { ...link.wrong!, error, identification: 'web-payment-S2' } } };

        let root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                              smartphone, root => root.querySelector('.live-wrong') !== null);

        assert.match(root.querySelector('.live-wrong')!.textContent!, /identified by\s*web-payment-S2[^]*It is of another session/);

        current = liveLinkSession({ liveLink: { ...liveLinkSession().liveLink!, paymentReference: null } });

        root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                          smartphone, root => root.querySelector('.session-live-link') !== null);

        assert.match(root.querySelector('.session-live-link')!.textContent!, /Payment reference\s*none given: that its values are of this payment is not proven/);

    });

    it('says where the hand-over came from, and which link and which payment reference are bound to the operator', async () => {

        const link = liveLinkSession().liveLink!;

        current = liveLinkSession({ liveLink: { ...link, stopLink: 'pay.gef.example', disputeLink: 'other.example',
                                                bound: { stopLink: true, disputeLink: false, paymentReference: true, paymentLink: false } } });

        let root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                              smartphone, root => root.querySelector('.session-live-link') !== null);

        let text = root.querySelector('.session-live-link')!.textContent!;

        assert.match(text, /Hand-over\s*from pay\.gef\.example, the host of the web payment page its proof names/);
        assert.match(text, /Payment reference\s*web-payment-S1: every signed value is to name it -\s*from the web payment page its proof names/);
        assert.match(text, /Stop link\s*at pay\.gef\.example, the host of the web payment page its proof names/);
        assert.match(text, /Dispute link\s*at other\.example, not pay\.gef\.example, the host of the web payment page its proof names: not proven to be its operator's/);

        current = liveLinkSession({ liveLink: { ...link, handOver: null, webPaymentHost: null, stopLink: 'pay.gef.example',
                                                bound: { stopLink: false, disputeLink: false, paymentReference: false, paymentLink: false } } });

        root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                          smartphone, root => root.querySelector('.session-live-link') !== null);

        text = root.querySelector('.session-live-link')!.textContent!;

        assert.match(text, /Hand-over\s*none taken: what its page gave was typed or pasted/);
        assert.match(text, /web-payment-S1: every signed value is to name it -\s*typed or pasted, not proven to be that of its page/);
        assert.match(text, /Stop link\s*at pay\.gef\.example: not proven to be its operator's, as its proof names no web payment page/);

    });

    it('says what its tariff makes of what it charged, its price agreement and its receipt against its cost, and asks its payment', async () => {

        const link = liveLinkSession().liveLink!;

        current = liveLinkSession({
                      cost:      { amount: 14, pricePerKWh: 0.65, currency: 'EUR', tariffId: 'DE*GEF*T_DC', agreed: true,
                                   worked: { currency: 'EUR', amount: 14, exact: false, vatStated: false, limit: null,
                                             notes: [ 'Its element 2 applies at a current no meter value says: it is taken as one that does not.' ],
                                             components: [ { element: 1, dimension: 'flat',   quantity: 1,  unit: '',    price: 1,    vat: null, amount: 1 },
                                                           { element: 1, dimension: 'energy', quantity: 20, unit: 'kWh', price: 0.65, vat: null, amount: 13 } ] } },
                      liveLink:  { ...link, paymentLink: 'pay.gef.example', bound: { ...link.bound, paymentLink: true },
                                   payment: { askedAt: '2026-10-10T08:20:00Z', problem: 'pay.gef.example answered 404 Not Found, not the payment of the session.',
                                              agreement: { cameAt: '2026-10-10T08:01:00Z', holds: true, error: null, tariffId: 'DE*GEF*T_DC', priceStatementDigest: 'ab12',
                                                           signer: 'DE*GEF', signedAt: '2026-10-10T08:00:30Z', keyId: 'k1' },
                                              receipt: null } } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.cost-parts') !== null && root.querySelector('.btn.ask-payment') !== null);

        const text = root.textContent!;

        assert.match(text, /Cost[^]*at its tariff DE\*GEF\*T_DC, as its operator agreed it/);
        assert.match(root.querySelector('.cost-parts')!.textContent!, /flat fee[^]*energy[^]*kWh at/);
        assert.match(text, /Its tariff states no VAT/);
        assert.match(root.querySelector('.cost-not-exact')!.textContent!, /Not exact: Its element 2 applies at a current/);

        const live = root.querySelector('.session-live-link')!.textContent!;

        assert.match(live, /Payment link\s*at pay\.gef\.example, the host of the web payment page its proof names/);
        assert.match(live, /Price agreement\s*holds the tariff DE\*GEF\*T_DC, signed by its operator DE\*GEF for this session/);
        assert.match(live, /Receipt\s*none came yet/);
        assert.match(live, /Asked last[^]*answered 404 Not Found/);

        root.querySelector<HTMLButtonElement>('.btn.ask-payment')!.click();

        await until(() => asked.some(one => one.method === 'POST' && one.path === `/charging/sessions/${current.id}/payment`),
                    'Ask its payment now did not ask the smartphone');
        await until(() => /Receipt\s*does not hold/.test(root.querySelector('.session-live-link')!.textContent!), 'the receipt is not shown');

        assert.match(root.querySelector('.session-live-link')!.textContent!, /does not hold\s*the page took[^]*and it costs[^]*as this phone works it out\s*- signed by its operator[^]*1\.5 EUR more/);
        assert.equal(root.querySelector('.btn.ask-payment'), null, 'Ask its payment now, where its receipt came');

    });

    it('shows a session started at a station offline: stopped there alone, its price not known', async () => {

        current = stationSession();

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:run' ],
                                smartphone, root => root.querySelector('.session-at-station') !== null);

        const station = root.querySelector('.session-live-link')!.textContent!;

        assert.match(station, /At the station/);
        assert.match(station, /DE\*GEF\*S2/);
        assert.match(station, /at the station alone, over NFC or BLE/);
        assert.match(station, /with its bill, at DE\*GDF/);
        assert.match(station, /0f1e2d3c4b5a69788796a5b4c3d2e1f0/);
        assert.doesNotMatch(station, /Handed over|web payment page its proof names/);
        assert.match(root.textContent!, /Cost\s*not known/);
        assert.match(root.textContent!, /Connector\s*not known/);
        assert.match(root.querySelector('.session-reported')!.textContent!, /at the station DE\*GEF\*S2, offline, and stopped there alone[^]*its bill says what it costs|what it costs, its bill says/);
        assert.equal(root.querySelector('.btn.danger'), null, 'Stop, of a session stopped at the station alone');

    });

    it('takes a session at a station as over, where this phone heard nothing of the station for long', async () => {

        const base = stationSession();

        current = stationSession({ status: 'finished', station: { ...base.station!, silentSince: '2026-10-12T08:30:00Z' } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:run' ],
                                smartphone, root => root.querySelector('.session-at-station') !== null);

        assert.match(root.querySelector('.session-reported')!.textContent!, /heard nothing of the station since[^]*takes the charge as over/);
        assert.equal(root.querySelector('.btn.danger'), null, 'Stop, of a session over');

    });

    it('says a station whose key has no certificate yet is not proven, and its signature not checked yet', async () => {

        const base = stationSession();

        current = stationSession({ station: { ...base.station!, proven: false, certified: false } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:run' ],
                                smartphone, root => root.querySelector('.session-at-station') !== null);

        assert.match(root.querySelector('.session-at-station')!.textContent!, /Proven\s*no: its key has no certificate yet[^]*"kid" alone[^]*checked once its key is known/);
        assert.match(root.querySelector('.session-reported')!.textContent!, /whose key has no certificate yet: not proven, and its signature not checked yet/);

    });

    it('says a station proven afterwards, and one whose challenge does not hold', async () => {

        const base = stationSession();

        current = stationSession({ station: { ...base.station!, proven: true, checkedAt: '2026-12-11T20:00:00Z' } });

        let root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:run' ],
                              smartphone, root => root.querySelector('.session-at-station') !== null);

        assert.match(root.querySelector('.session-at-station')!.textContent!, /Proven\s*afterwards, at [^]*leads to a root of its operator the e-mobility provider gave/);

        current = stationSession({ station: { ...base.station!, proven: false, checkedAt: '2026-12-11T20:00:00Z',
                                              doesNotHold: "The station's key is not one of its operator's: no chain to a trust anchor." } });

        root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:run' ],
                          smartphone, root => root.querySelector('.session-at-station') !== null);

        assert.match(root.querySelector('.session-at-station .form-error')!.textContent!, /no: its challenge does not hold[^]*no chain to a trust anchor[^]*may have gone to somebody else than the operator/);
        assert.match(root.querySelector('.session-reported')!.textContent!, /whose challenge does not hold[^]*its key is not one of its operator's/);

    });

    it('says no signed start value came over a live link yet, and one that could not be checked', async () => {

        const link = liveLinkSession().liveLink!;

        current = liveLinkSession({ liveLink: { ...link, start: null } });

        let root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                              smartphone, root => root.querySelector('.live-start') !== null);

        assert.ok(root.querySelector('.live-start.pending'));
        assert.match(root.querySelector('.live-start')!.textContent!, /No signed start value came over it yet/);

        current = liveLinkSession({ liveLink: { ...link, start: { ...link.start!, holds: null, keyId: null, meterId: null, result: null,
                                                                  error: 'No key of the meter DC-2026-001 of DE*GEF*E2*1 is attested for when it was measured.' } } });

        root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                          smartphone, root => root.querySelector('.live-start') !== null);

        assert.ok(root.querySelector('.live-start.unchecked'));
        assert.match(root.querySelector('.live-start')!.textContent!, /not checked\s*Start value/);
        assert.match(root.querySelector('.live-start')!.textContent!, /is attested for when it was measured/);
        assert.equal(root.querySelector('.live-start .error-box'), null, 'a session stopped that was not');

    });

    it('names the charging ticket it was started with, and nothing secret of it', async () => {

        current = session({ status: 'stopped', endedAt: '2026-10-10T08:10:00Z', stoppedBy: 'root',
                            ticket: { id: '9f2c41d08a7e3b65c0ffee0123456789', party: 'DE*GDF',
                                      notBefore: '2026-10-10T08:00:00Z', notAfter: '2026-10-10T09:00:00Z',
                                      keyThumbprint: '6cab95a41a13b2c42f552b7c81248078b3f319afe7d3caf133bc4b4dbead1605',
                                      issuerFingerprint: '0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0' } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                smartphone, root => root.querySelector('.session-ticket') !== null);

        const ticket = root.querySelector('.session-ticket')!.textContent!;

        assert.match(ticket, /9f2c41d08a7e3b65c0ffee0123456789/);
        assert.match(ticket, /DE\*GDF/);
        assert.match(ticket, /6cab95a41a13b2c42f552b7c81248078b3f319afe7d3caf133bc4b4dbead1605/);
        assert.match(root.textContent!, /the e-mobility provider issued its ticket/);
        assert.equal(root.querySelector('.session-start'), null, 'a start through the provider nobody made');

    });

    it('names the start and the stop the provider countersigned', async () => {

        current = session({ status: 'stopped', endedAt: '2026-10-10T08:10:00Z', stoppedBy: 'root',
                            ticket: { id: '9f2c41d08a7e3b65c0ffee0123456789', party: 'DE*GDF',
                                      notBefore: '2026-10-10T08:00:00Z', notAfter: '2026-10-10T09:00:00Z',
                                      keyThumbprint: '6cab95a41a13b2c42f552b7c81248078b3f319afe7d3caf133bc4b4dbead1605',
                                      issuerFingerprint: '0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0' },
                            start:  { token: 'T-9F2C41D08A7E3B65', authorizationReference: '8e1c0ffee0123456789abcdef0123456',
                                      requestDigest: 'a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90',
                                      countersignedAt: '2026-10-10T08:00:02Z',
                                      stopRequestDigest: 'ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100',
                                      stopCountersignedAt: '2026-10-10T08:10:01Z' } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                smartphone, root => root.querySelector('.session-start') !== null);

        const start = root.querySelector('.session-start')!.textContent!;

        assert.match(start, /T-9F2C41D08A7E3B65/);
        assert.match(start, /8e1c0ffee0123456789abcdef0123456/);
        assert.match(start, /a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90/);
        assert.match(start, /ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100/);
        assert.match(root.textContent!, /Started through the e-mobility provider, which countersigned the start/);
        assert.doesNotMatch(root.textContent!, /nothing was charged for real/);

    });

    it('shows the limits of its charging ticket against what was charged, and says which is over its limit', async () => {

        current = session({ status: 'stopped', endedAt: '2026-10-10T08:10:00Z', stoppedBy: 'root',
                            ticket: { id: '9f2c41d08a7e3b65c0ffee0123456789', party: 'DE*GDF',
                                      notBefore: '2026-10-10T08:00:00Z', notAfter: '2026-10-10T09:00:00Z',
                                      keyThumbprint: '6cab95a41a13b2c42f552b7c81248078b3f319afe7d3caf133bc4b4dbead1605',
                                      issuerFingerprint: '0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0',
                                      limits: { kWh: 10, minutes: 30 } },
                            ticketLimits: [ { kind: 'energy', limit: 10,   unit: 'kWh', value: 12.5, signed: true,  kept: false },
                                            { kind: 'time',   limit: 1800, unit: 's',   value: 600,  signed: false, kept: true  } ] });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                smartphone, root => root.querySelector('.session-ticket .ticket-limits') !== null);

        const ticket = root.querySelector('.session-ticket')!;
        const limits = [ ...ticket.querySelectorAll('.ticket-limits li') ];

        assert.match(ticket.textContent!, /Limited to\s*10 kWh, 30 min/);
        assert.equal(limits.length, 2);
        assert.equal(limits[0]!.className, 'exceeded');
        assert.match(limits[0]!.textContent!, /Limit 10 kWh\s+12[.,]5 kWh - over its limit, as its meter signed/);
        assert.equal(limits[1]!.className, 'kept');
        assert.match(limits[1]!.textContent!, /Limit 30 min 00 s\s+10 min 00 s, as reported so far, signed by nobody/);

    });

    it("shows a session the provider reports with the operator's figures, and no power, target or time it is full at", async () => {

        current = reportedSession();

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.session-reported') !== null);

        const text = root.textContent!;

        assert.match(root.querySelector('.session-status')!.textContent!, /charging/);
        assert.match(text, /as the operator reports it/);
        assert.match(text, /The figures are the charge point operator's, as it reports the session\./);
        assert.match(text, /Charging since/);
        assert.doesNotMatch(text, /Power/);
        assert.doesNotMatch(text, /Progress|Full at/);
        assert.doesNotMatch(text, /simulated/i);
        assert.equal(root.querySelector('progress.session-progress'), null, 'a progress of what OCPI does not tell');
        assert.ok(root.querySelector('.btn.danger'), 'no Stop for a session that charges');

    });

    it('shows the live link the provider passed on beside what it reports: stopped through the provider, and no link of a page', async () => {

        const link = liveLinkSession().liveLink!;

        current = reportedSession({ provider: { ...reportedSession().provider!, liveLink: true },
                                    liveLink: { ...link, passedOnBy: 'DE*GDF', paymentReference: 'T-9F2C41D08A7E3B65', handOver: null, webPaymentHost: null,
                                                stopLink: null, disputeLink: null, paymentLink: null, payment: null, limit: null, limits: [],
                                                bound: { stopLink: false, disputeLink: false, paymentReference: false, paymentLink: false } } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.session-live-link') !== null);

        const card = root.querySelector('.session-live-link')!.textContent!;
        const said = root.querySelector('.session-reported')!.textContent!;

        assert.match(card, /Passed on\s*.* by DE\*GDF, as its operator gave it/);
        assert.match(card, /Token\s*T-9F2C41D08A7E3B65: every signed value is to name it -\s+the token of its start, which DE\*GDF countersigned/);
        assert.match(card, /Stopped\s*through DE\*GDF/);
        assert.match(card, /Dispute\s*none through DE\*GDF/);
        assert.doesNotMatch(card, /Hand-over|Stop link|Dispute link|Payment link|Payment reference|web payment page/);
        assert.ok(root.querySelector('.session-live-link .passed-on'), 'not said whose word the live link is');

        assert.match(said, /The figures are the charge point operator's, as it reports the session\./);
        assert.match(said, /It follows the live link its operator gave, which DE\*GDF passed on/);
        assert.doesNotMatch(said, /web payment page/);

        assert.ok(root.querySelector('.session-ticket'), 'it is no session through the provider any more');
        assert.ok(root.querySelector('.btn.danger'), 'no Stop for a session that is stopped through the provider');

    });

    it('says that a wrong value over the live link the provider passed on stopped the session, and its station through the provider', async () => {

        const wrong = wrongStartSession().liveLink!;

        current = reportedSession({ status: 'stopped', endedAt: '2026-10-10T08:10:00Z', stoppedBy: 'this phone',
                                    stoppedBecause: 'Its signed start meter value is a wrong one: The signature is not the meter\'s.',
                                    liveLink: { ...wrong, passedOnBy: 'DE*GDF', paymentReference: 'T-9F2C41D08A7E3B65', handOver: null, webPaymentHost: null,
                                                stopLink: null, disputeLink: null, dispute: null, paymentLink: null, payment: null,
                                                stop: { requestedAt: '2026-10-10T08:10:01Z', requestedBy: 'this phone', accepted: true,
                                                        answer: 'DE*GDF countersigned the stop of the token T-9F2C41D08A7E3B65.' } } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.session-live-link') !== null);

        const text = root.textContent!;

        assert.match(text, /This phone stopped the session: its signed start meter value is a wrong one\. This phone stopped the station through DE\*GDF at/);
        assert.match(text, /There is no dispute through DE\*GDF: take it up with DE\*GDF\./);
        assert.doesNotMatch(text, /web payment page/);
        assert.equal(root.querySelector('.btn.dispute'), null, 'a dispute is offered where there is none');
        assert.equal(root.querySelector('.btn.danger'),  null, 'Stop for a session that is stopped');

    });

    it('offers Stop while the operator has not reported charging yet', async () => {

        current = reportedSession({ status: 'starting', energyKWh: 0, durationSeconds: 0,
                                    cost: { amount: 0, pricePerKWh: 0.49, currency: 'EUR', reported: false },
                                    provider: { state: 'started', receivedAt: '2026-10-10T08:00:05Z', cdr: false } });

        delete current.chargingSince;

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.session-reported') !== null);

        assert.match(root.querySelector('.session-status')!.textContent!, /starting/);
        assert.match(root.textContent!, /has not reported charging yet/);
        assert.doesNotMatch(root.textContent!, /says nothing of the cost/, 'no cost to say nothing of before there is a session');
        assert.ok(root.querySelector('.btn.danger'), 'no Stop for a session that starts');

    });

    it('says the provider took the charging ticket of a session back, when and by whom', async () => {

        current = reportedSession({ provider: { ...reportedSession().provider!, state: 'ended',
                                                revokedAt: '2026-10-10T08:20:00Z', revokedBy: 'operator' } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                smartphone, root => root.querySelector('.session-reported') !== null);

        assert.match(root.querySelector('.session-reported')!.textContent!, /took its charging ticket back at [^]*\(operator\), and blocked its token\./);

    });

    it('says why a start failed, and offers no Stop', async () => {

        current = reportedSession({ status: 'failed', energyKWh: 0, durationSeconds: 0, endedAt: '2026-10-10T08:00:09Z',
                                    cost: { amount: 0, pricePerKWh: 0.49, currency: 'EUR', reported: false },
                                    provider: { state: 'failed', receivedAt: '2026-10-10T08:00:10Z', cdr: false, result: 'EVSE_OCCUPIED' } });

        delete current.chargingSince;

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.session-reported') !== null);

        assert.match(root.querySelector('.session-status')!.textContent!, /failed/);
        assert.match(root.textContent!, /did not start it: it answered EVSE_OCCUPIED/);
        assert.match(root.textContent!, /Ended/);
        assert.equal(root.querySelector('.btn.danger'), null, 'Stop for a start that failed');

    });

    it('says the figures are of the charge detail record once it came, and its cost where the operator says none', async () => {

        current = reportedSession({ status: 'finished', energyKWh: 12.5, endedAt: '2026-10-10T09:30:00Z',
                                    cost: { amount: 6.13, pricePerKWh: 0.49, currency: 'EUR', reported: false },
                                    provider: { state: 'ended', receivedAt: '2026-10-10T09:31:00Z', cdr: true, result: 'ACCEPTED', sessionStatus: 'COMPLETED' } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.session-reported') !== null);

        assert.match(root.textContent!, /from its charge detail record/);
        assert.match(root.textContent!, /says nothing of the cost: that is what was charged, times the price per kWh/);
        assert.match(root.textContent!, /per kWh\)/);
        assert.equal(root.querySelector('.btn.danger'), null);

    });

    it('says the meter signed the values of the charge detail record, and the price the operator stated for its start', async () => {

        current = reportedSession({ status: 'finished', energyKWh: 12.5, endedAt: '2026-10-10T09:30:00Z',
                                    cost: { amount: 8.13, pricePerKWh: 0.65, currency: 'EUR', reported: true },
                                    provider: { state: 'ended', receivedAt: '2026-10-10T09:31:00Z', cdr: true, result: 'ACCEPTED', sessionStatus: 'COMPLETED' },
                                    check: sessionCheck() });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                smartphone, root => root.querySelector('.session-check') !== null);

        const check = root.querySelector('.session-check')!.textContent!;

        assert.match(check, /signed by the meter/);
        assert.equal(root.querySelectorAll('.meter-value.verified').length, 2);
        assert.match(check, /12[.,]500 kWh in all/);
        assert.match(check, /The record says\s*12[.,]500 kWh\s*the same/);
        assert.match(check, /95ceb48cc35ae3335c7f06fa0a8b8aff446da032057708eec66a7edc371591f6/);
        assert.match(check, /identified by this start/);
        assert.match(check, /not a key the record names itself/);
        assert.match(root.querySelector('.session-price')!.textContent!, /DE\*GEF, for EVSE DE\*GEF\*E2\*1/);
        assert.match(root.querySelector('.session-price')!.textContent!, /The operator signed no assignment of it to this session/);
        assert.doesNotMatch(check, /counted with/);

    });

    it('says a price the operator assigned to a session through the provider is the one it charges the provider', async () => {

        const checked = sessionCheck();

        current = reportedSession({ status: 'finished', energyKWh: 12.5, endedAt: '2026-10-10T09:30:00Z',
                                    provider: { state: 'ended', receivedAt: '2026-10-10T09:31:00Z', cdr: true },
                                    check: { ...checked, price: { ...checked.price!, applicability: 'bound', agreement: 'valid' } } });

        const bound = (await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                  smartphone, root => root.querySelector('.session-price') !== null)).querySelector('.session-price')!.textContent!;

        assert.match(bound, /assigned to this session by the operator: the price it charges the e-mobility provider for it, not the one the provider charges you/);
        assert.doesNotMatch(bound, /signed no assignment/);

        current = reportedSession({ status: 'finished', energyKWh: 12.5, endedAt: '2026-10-10T09:30:00Z',
                                    provider: { state: 'ended', receivedAt: '2026-10-10T09:31:00Z', cdr: true },
                                    check: { ...checked, price: { ...checked.price!, applicability: 'unsupported', agreement: 'valid',
                                                                  diagnostics: [ 'EMP/contract terms, variable binding, unknown price profile or conditional elements are not established by this profile' ] } } });

        const unsupported = (await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                        smartphone, root => root.querySelector('.session-price') !== null)).querySelector('.session-price')!.textContent!;

        assert.match(unsupported, /assigned to this session by the operator, of terms this phone does not establish: EMP\/contract terms/);
        assert.doesNotMatch(unsupported, /signed no assignment/);

    });

    it("says which meter value is not the meter's, and why, and where the phone counted with another price", async () => {

        const checked = sessionCheck();

        const forged: MeterValueCheck = { ...checked.meterValues!.values[1]!, verified: false, result: 'InvalidSignature',
                                          error: 'It is not signed by the key 95ceb48c… of the meter DC-2026-001: InvalidSignature.' };

        current = reportedSession({ status: 'finished', endedAt: '2026-10-10T09:30:00Z',
                                    provider: { state: 'ended', receivedAt: '2026-10-10T09:31:00Z', cdr: true },
                                    check: { ...checked,
                                             price:        { ...checked.price!, matchesSession: false },
                                             meterValues:  { ...checked.meterValues!, verified: false, values: [ checked.meterValues!.values[0]!, forged ],
                                                             endKWh: 1000, energyKWh: null, energyMatches: null, expectedCost: null, costMatches: null } } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                smartphone, root => root.querySelector('.session-check') !== null);

        const check = root.querySelector('.session-check')!.textContent!;

        assert.match(check, /not all signed by the meter/);
        assert.equal(root.querySelectorAll('.meter-value.not-verified').length, 1);
        assert.match(root.querySelector('.meter-value.not-verified')!.textContent!, /not the meter's/);
        assert.match(root.querySelector('.meter-value.not-verified')!.textContent!, /InvalidSignature/);
        assert.match(check, /no begin and end the meter signed/);
        assert.match(check, /this phone counted with/);

    });

    it('says nothing of it is checked where the identity keys that attested its station are no longer trusted', async () => {

        current = reportedSession({ check: { checkedAt: '2026-10-10T09:31:00Z',
                                             error: "Nothing of it is checked: none of the identity keys of the trust anchor of 'QA' is trusted here." } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                smartphone, root => root.querySelector('.session-check') !== null);

        assert.match(root.querySelector('.check-error')!.textContent!, /Nothing of it is checked/);
        assert.equal(root.querySelector('.meter-values-pending'), null, 'a promise of a check that will not come');
        assert.equal(root.querySelector('.session-price'), null);

    });

    it('says the meter values are checked once the charge detail record came', async () => {

        const checked = sessionCheck();

        delete checked.meterValues;

        current = reportedSession({ check: checked });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('.session-check') !== null);

        assert.ok(root.querySelector('.meter-values-pending'), 'no word of the meter values to come');
        assert.match(root.querySelector('.session-price')!.textContent!, /0[.,]65/);

    });

    it('says so where there is no such session', async () => {

        const root = await open(sessionPage, '/charging/sessions/NOSUCHONE', [ 'charging:read' ],
                                smartphone, root => root.querySelector('.error-box') !== null);

        assert.match(root.querySelector('.error-box')!.textContent!, /no charging session 'NOSUCHONE'/);

    });

    it("says a value of a live link between the start and the end is its operator's, and counts for nothing", async () => {

        const link = liveLinkSession().liveLink!;

        current = liveLinkSession({ liveLink: { ...link,
                                                readings: [ { ...link.readings[0]!, signedBy: 'meter' }, { ...link.readings[1]!, signedBy: 'operator' } ],
                                                values:   { ...link.values, holding: 1, byOperator: 1 } } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                smartphone, root => root.querySelector('.session-live-link') !== null);

        assert.equal(root.querySelectorAll('ul.live-readings li.verified').length,    2);
        assert.equal(root.querySelectorAll('ul.live-readings li.by-operator').length, 1, 'a reading its operator signed is not said to be its');
        assert.match(root.textContent!, /1 signed value between the start and the end is its operator's[^]*counts for nothing/);
        assert.doesNotMatch(root.textContent!, /after it is the meter's as well/);

    });

    it("says a meter value of the charge detail record between its start and its end is its operator's", async () => {

        const checked   = sessionCheck();
        const between: MeterValueCheck = { ...checked.meterValues!.values[0]!, nature: 'Intermediate', signedBy: 'operator', operatorId: 'DE*GEF', keyId: 'c0ffee' };

        current = reportedSession({ status: 'finished', endedAt: '2026-10-10T09:30:00Z',
                                    provider: { state: 'ended', receivedAt: '2026-10-10T09:31:00Z', cdr: true },
                                    check: { ...checked,
                                             meterValues: { ...checked.meterValues!, values: [ checked.meterValues!.values[0]!, between, checked.meterValues!.values[1]! ] } } });

        const root = await open(sessionPage, `/charging/sessions/${current.id}`, [ 'charging:read' ],
                                smartphone, root => root.querySelector('.session-check') !== null);

        const check = root.querySelector('.session-check')!.textContent!;

        assert.match(check, /signed by the meter, between by its operator/);
        assert.equal(root.querySelectorAll('.meter-value.verified').length, 3);
        assert.match(root.querySelectorAll('.meter-value')[1]!.textContent!, /its operator's[^]*signed by its operator DE\*GEF/);

    });

});
