import { api, type ChargingSession, type LiveLinkEndCheck, type LiveLinkEnding, type LiveLinkFollow, type LiveLinkPayment, type LiveLinkStartCheck, type LiveLinkValueCheck, type LiveLinkWrongValue, type MeterValueCheck, type SessionCheck, type SessionCost, type StationStart, type TicketLimitValue } from '../api/client';
import { auth } from '../auth';
import { dayAndTime, disputeInWords, duration, isRunning, limitFigure, money, reportedInWords, sessionStatusClass, sessionStatusWord, stationStopInWords, withUnit } from '../charging/words';
import { standardWord } from '../map/stations';
import { toURL } from '@node/basePath';
import type { Page } from '@node/router';
import { reloadButton, shell } from '@node/shell';
import { errorMessage } from '@node/ui';
import { html, nothing, render, type TemplateResult } from '@node/view';


/** A limit of a charging ticket, or what was charged against it, in words: "20 kWh", "1 h 30 min". */
function ticketLimitFigure(Limit: TicketLimitValue, Figure: number): string {
    return Limit.kind === 'energy'
               ? `${Figure.toLocaleString(undefined, { maximumFractionDigits: 3 })} kWh`
               : duration(Figure);
}

/**
 * One charging session, with everything there is to know about it: where,
 * at which charge point, from when to when, what it charged and what it
 * cost - and, while it still starts or charges, its figures asked for again
 * every two seconds and Stop - of one the web payment page of its operator
 * started, where the page gave a stop link. One this phone disputes says
 * why and how, and offers to dispute it again where the page did not take
 * it. One started through the e-mobility provider shows the live link its
 * operator gave and the provider passed on, where it did: what its meter
 * signs, checked as it comes. A session the e-mobility
 * provider reports has no power, no target and no time it is full at: OCPI
 * tells none of them.
 * One at a station of a roaming network says how it holds against what it
 * kept of the station: whether the meter signed the values of its charge
 * detail record, and the price the operator stated for its start.
 */
export const sessionPage: Page = {

    title: params => `Charging session ${params['id'] ?? ''}`.trim(),

    render({ root, params, url }) {

        // From the route - and from the address where a page is opened
        // without one, as a test opens it.
        const id = params['id'] ?? decodeURIComponent(url.pathname.split('/').pop() ?? '');

        const content = shell(root, {
            active:    '/charging/history',
            title:     'Charging session',
            subtitle:  id,
            actions:   reloadButton(() => load())
        });

        render(content, html`<div class="loading">Loading ...</div>`);

        const mayStop = auth.can('charging', 'run');

        let cancelled      = false;
        let stopping       = false;
        let disputing      = false;
        let asking         = false;
        let askFailed:     string | null = null;
        let failed:        string | null = null;
        let disputeFailed: string | null = null;
        let timer:     ReturnType<typeof setTimeout> | undefined;


        function kv(Key: string, Value: TemplateResult | string): TemplateResult {
            return html`<div class="kv"><span class="k">${Key}</span><span class="v">${Value}</span></div>`;
        }


        function matches(Matches: boolean | null): TemplateResult | typeof nothing {
            return Matches === null
                       ? nothing
                       : Matches
                             ? html`<span class="chip ok"><i class="fa-solid fa-check"></i> the same</span>`
                             : html`<span class="chip bad"><i class="fa-solid fa-xmark"></i> not the same</span>`;
        }


        /** How the session holds against what it kept of the station of the roaming network. */
        function checkView(check: SessionCheck, session: ChargingSession): TemplateResult {

            const values  = check.meterValues;
            const price   = check.price;

            return html`
                <section class="card session-check">

                    <h2><i class="fa-solid fa-shield-halved"></i> Checked</h2>

                    ${check.error !== null ? html`<div class="error-box check-error">${check.error}</div>` : nothing}

                    ${check.error === null && values === undefined ? html`
                        <p class="small muted meter-values-pending">
                            The meter values are checked once the charge detail record came, with the key of the
                            energy meter the station's proof gave when they were measured.
                        </p>
                    ` : nothing}

                    ${values !== undefined ? html`
                        <h3>
                            Meter values
                            ${values.verified
                                  ? values.values.some(value => value.signedBy === 'operator')
                                        ? html`<span class="chip ok"><i class="fa-solid fa-check"></i> signed by the meter, between by its operator</span>`
                                        : html`<span class="chip ok"><i class="fa-solid fa-check"></i> signed by the meter</span>`
                                  : html`<span class="chip bad"><i class="fa-solid fa-xmark"></i> not all signed by the meter</span>`}
                        </h3>
                        ${values.error !== null ? html`<div class="error-box meter-values-error">${values.error}</div>` : nothing}
                        <div class="kv-list">
                            ${values.energyKWh !== null && values.startKWh !== null && values.endKWh !== null
                                  ? kv('Signed', `${withUnit(values.startKWh, 'kWh', 3)} to ${withUnit(values.endKWh, 'kWh', 3)}, ${withUnit(values.energyKWh, 'kWh', 3)} in all`)
                                  : kv('Signed', 'no begin and end the meter signed')}
                            ${values.cdrEnergyKWh !== null
                                  ? kv('The record says', html`${withUnit(values.cdrEnergyKWh, 'kWh', 3)} ${matches(values.energyMatches)}`)
                                  : nothing}
                            ${values.expectedCost !== null && price?.selected
                                  ? kv('At the price', html`${money(values.expectedCost, price.selected.currency)}
                                                            ${values.cdrCost !== null ? html`<span class="muted">- the record says ${money(values.cdrCost, price.selected.currency)}</span>` : nothing}
                                                            ${matches(values.costMatches)}`)
                                  : nothing}
                        </div>
                        <ul class="meter-values">
                            ${values.values.map(value => meterValueView(value))}
                        </ul>
                        <p class="small muted">
                            Each checked with the key the station's proof gave for the meter of ${session.evse.evseId} at
                            the time the meter signed - not a key the record names itself. That the meter's clock was
                            right is not proven.
                        </p>
                    ` : nothing}

                    ${price !== undefined ? html`
                        <h3>Price</h3>
                        <div class="session-price">
                            ${price.error !== null
                                  ? html`<div class="error-box price-error">${price.error}</div>`
                                  : price.selected !== null
                                        ? html`
                                              <div class="kv-list">
                                                  ${kv('Stated', html`${price.selected.pricePerKWh !== null
                                                                             ? `${money(price.selected.pricePerKWh, price.selected.currency)} per kWh`
                                                                             : 'no price per kWh'}
                                                                       ${price.matchesSession === false
                                                                             ? html`<span class="chip bad">this phone counted with ${money(session.cost.pricePerKWh, session.cost.currency)}</span>`
                                                                             : nothing}`)}
                                                  ${kv('By',       `${price.selected.signer}, for ${price.selected.entityType} ${price.selected.entityId}, number ${price.selected.sequence}, signed ${dayAndTime(price.selected.signedAt)}`)}
                                                  ${price.selected.tariffId !== null ? kv('Tariff', html`<span class="mono">${price.selected.tariffId}</span>`) : nothing}
                                              </div>
                                              <p class="small muted">
                                                  ${price.applicability === 'bound'
                                                        ? session.start !== undefined
                                                              ? 'In force when it started, and assigned to this session by the operator: the price it charges the e-mobility provider for it, not the one the provider charges you.'
                                                              : 'In force when it started, and assigned to this session by the operator.'
                                                        : price.agreement === 'valid'
                                                              ? `In force when it started, and assigned to this session by the operator, of terms this phone does not establish: ${price.diagnostics[0] ?? 'of no profile it knows.'}`
                                                              : 'In force for this charge point when it started. The operator signed no assignment of it to this session.'}
                                              </p>`
                                        : html`<p class="small muted price-none">
                                                   ${price.signatures === 'missing'
                                                         ? 'The operator stated no price for this charge point: what it costs is the tariff the station\'s proof gives.'
                                                         : (price.diagnostics[0] ?? 'No price statement was in force when it started.')}
                                               </p>`}
                        </div>
                    ` : nothing}

                    <p class="small muted">Checked ${dayAndTime(check.checkedAt)}, under the identity keys of the roaming network trusted now.</p>

                </section>
            `;

        }


        /** What the tariff of a session makes of what it charged when, part by part - and why not exactly, where it could not decide. */
        function costView(cost: SessionCost): TemplateResult {

            const worked = cost.worked!;

            const dimension = { energy: 'energy', flat: 'flat fee', time: 'time charging', parking: 'time parked' } as const;

            return html`
                <ul class="cost-parts">
                    ${worked.components.map(part => html`
                        <li>
                            <span>${dimension[part.dimension]}</span>
                            <span class="muted">${part.dimension === 'flat'
                                                      ? money(part.price, worked.currency)
                                                      : `${withUnit(part.quantity, part.unit, 3)} at ${money(part.price, worked.currency)} per ${part.unit}`}${part.vat !== null ? `, ${part.vat} % VAT` : ''}</span>
                            <span>${money(part.amount, worked.currency)}</span>
                        </li>
                    `)}
                    ${worked.limit !== null ? html`<li class="muted">held at the ${worked.limit} its tariff says</li>` : nothing}
                </ul>
                ${!worked.vatStated && worked.components.length > 0
                      ? html`<div class="small muted">Its tariff states no VAT: its prices are taken as they are.</div>`
                      : nothing}
                ${!worked.exact
                      ? html`<div class="small form-error cost-not-exact">Not exact: ${worked.notes.join(' ')}</div>`
                      : nothing}
            `;

        }


        /** The payment of a session as its payment link says it: the price agreement of its operator, and the receipt of what the page took against its cost. */
        function paymentView(link: LiveLinkFollow, payment: LiveLinkPayment | null): TemplateResult {

            const agreement = payment?.agreement ?? null;
            const receipt   = payment?.receipt   ?? null;

            return html`
                ${kv('Price agreement', agreement === null
                                            ? 'none came yet: the price of the proof of its station is not bound to this session'
                                            : agreement.holds === true
                                                  ? html`<span class="chip ok"><i class="fa-solid fa-check"></i> holds</span> the tariff <span class="mono">${agreement.tariffId}</span>, signed by its operator ${agreement.signer} for this session`
                                                  : agreement.holds === false
                                                        ? html`<span class="chip bad"><i class="fa-solid fa-xmark"></i> does not hold</span> ${agreement.error}`
                                                        : html`<span class="muted">not checked yet: ${agreement.error}</span>`)}
                ${kv('Receipt',         receipt === null
                                            ? 'none came yet'
                                            : receipt.amount === undefined
                                                  ? html`<span class="muted">${receipt.error}</span>`
                                                  : html`${receipt.holds === true
                                                               ? html`<span class="chip ok"><i class="fa-solid fa-check"></i> holds</span>`
                                                               : receipt.holds === false
                                                                     ? html`<span class="chip bad"><i class="fa-solid fa-xmark"></i> does not hold</span>`
                                                                     : html`<span class="chip">not decided</span>`}
                                                         the page took ${money(receipt.amount, receipt.currency ?? '')}${receipt.cost !== null && receipt.cost !== undefined
                                                                                                                              ? `, and it costs ${money(receipt.cost, receipt.currency ?? '')} as this phone works it out`
                                                                                                                              : ''}
                                                         - ${receipt.signed === true ? 'signed by its operator' : 'not signed: the page\'s word'}
                                                         ${receipt.error !== null ? html`<div class="small">${receipt.error}</div>` : nothing}`)}
                ${payment?.problem !== null && payment?.problem !== undefined && (agreement === null || receipt === null)
                      ? kv('Asked last', html`${payment.askedAt !== null ? dayAndTime(payment.askedAt) : ''}: <span class="muted">${payment.problem}</span>`)
                      : nothing}
                ${mayStop && (receipt === null || agreement?.holds === null) ? html`
                    <div class="form-actions">
                        <button type="button" class="btn ask-payment" ?disabled=${asking} @click=${() => void askPayment()}>
                            <i class="fa-solid fa-receipt"></i> ${asking ? 'Asking ...' : 'Ask its payment now'}
                        </button>
                        ${askFailed !== null ? html`<span class="form-error" role="alert">${askFailed}</span>` : nothing}
                    </div>
                ` : nothing}
            `;

        }


        /** Whether a link the web payment page gave is bound to the operator of the station: at the host of the web payment page its proof names. */
        function boundWords(bound: boolean, link: LiveLinkFollow): string {
            return bound
                       ? ', the host of the web payment page its proof names'
                       : link.webPaymentHost !== null
                             ? `, not ${link.webPaymentHost}, the host of the web payment page its proof names: not proven to be its operator's`
                             : ': not proven to be its operator\'s, as its proof names no web payment page';
        }


        /**
         * The live link of a session: how it is followed, and what came over it - of one the web payment page of its
         * operator started, or of one started through the e-mobility provider, which passed it on.
         */
        function liveLinkView(link: LiveLinkFollow, station?: StationStart, party?: string): TemplateResult {

            const by = typeof link.passedOnBy === 'string' ? link.passedOnBy : null;

            return html`
                <section class="card session-live-link">

                    ${station !== undefined
                          ? html`<h2><i class="fa-solid fa-charging-station"></i> At the station</h2>`
                          : html`<h2><i class="fa-solid fa-tower-broadcast"></i> Live link</h2>`}

                    ${station !== undefined ? html`
                    <div class="kv-list session-at-station">
                        ${kv('Station',           html`<span class="mono">${station.station}</span>`)}
                        ${kv('Proven',            station.proven
                                                      ? typeof station.checkedAt === 'string'
                                                            ? `afterwards, at ${dayAndTime(station.checkedAt)}: its challenge leads to a root of its operator the e-mobility provider gave`
                                                            : 'by a root of its operator this phone holds'
                                                      : typeof station.doesNotHold === 'string'
                                                            ? html`<span class="form-error">no: its challenge does not hold, checked at ${dayAndTime(station.checkedAt ?? '')} - ${station.doesNotHold} Its charging ticket may have gone to somebody else than the operator: tell ${party ?? 'the e-mobility provider'}.</span>`
                                                            : station.certified === false
                                                                  ? 'no: its key has no certificate yet - it named its key by its "kid" alone -, and the signature of its challenge is checked once its key is known'
                                                                  : 'not yet: this phone holds no root of its operator, and its challenge is checked once the e-mobility provider gives one')}
                        ${kv('Start request',     html`SHA-256 <span class="commit">${station.request}</span>`)}
                        ${kv('Signed values',     link.lastUpdateAt !== null
                                                      ? `${link.documents}, the last at ${dayAndTime(link.lastUpdateAt)}, indicated by the station`
                                                      : 'none yet: the station indicates them while the phone is in reach, over BLE')}
                        ${kv('Identification',    html`<span class="mono">${link.paymentReference ?? ''}</span>: every signed value is to name the ticket's id, as the station started with it`)}
                        ${link.endedBecause !== null ? kv('Ended', link.endedBecause) : nothing}
                        ${kv('Stopped',           'at the station alone, over NFC or BLE')}
                        ${kv('Dispute',           `with its bill, at ${party ?? 'the e-mobility provider'}`)}
                        ${station.priceKnown ? nothing : kv('Price', 'not known: the map does not know the station, and its bill says what it costs')}
                    </div>
                    ` : html`
                    <div class="kv-list">
                        ${by !== null
                              ? kv('Passed on',   `${dayAndTime(link.handedOverAt)} by ${by}, as its operator gave it`)
                              : html`
                        ${kv('Handed over',       dayAndTime(link.handedOverAt))}
                        ${kv('Hand-over',         link.handOver !== null
                                                      ? html`from <span class="mono">${link.handOver}</span>, the host of the web payment page its proof names`
                                                      : 'none taken: what its page gave was typed or pasted')}`}
                        ${kv('From',              link.from !== null ? html`<span class="mono">${link.from}</span>` : 'its document itself')}
                        ${kv('Followed over',     link.transports.length > 0 ? link.transports.join(', ') : 'nothing')}
                        ${kv('Updates',           link.lastUpdateAt !== null
                                                      ? `${link.updates}, the last at ${dayAndTime(link.lastUpdateAt)}${link.lastTransport !== null ? ` over ${link.lastTransport}` : ''}`
                                                      : 'none yet')}
                        ${link.lastEndpoint !== null ? kv('Last from', html`<span class="mono">${link.lastEndpoint}</span>`) : nothing}
                        ${kv('Signed documents',  String(link.documents))}
                        ${by !== null
                              ? kv('Token',       html`<span class="mono">${link.paymentReference ?? ''}</span>: every signed value is to name it -
                                                       the token of its start, which ${by} countersigned`)
                              : kv('Payment reference', link.paymentReference !== null
                                                      ? html`<span class="mono">${link.paymentReference}</span>: every signed value is to name it -
                                                             ${link.bound.paymentReference ? 'from the web payment page its proof names' : 'typed or pasted, not proven to be that of its page'}`
                                                      : 'none given: that its values are of this payment is not proven')}
                        ${link.problem      !== null ? kv('Now',   link.problem)      : nothing}
                        ${link.endedBecause !== null ? kv('Ended', link.endedBecause) : nothing}
                        ${by !== null
                              ? kv('Stopped',     `through ${by}, with a stop request the key of its ticket signs`)
                              : kv('Stop link',   link.stopLink !== null ? html`at <span class="mono">${link.stopLink}</span>${boundWords(link.bound.stopLink, link)}` : 'none given: it is stopped at the page')}
                        ${link.stop !== null ? kv('Stop asked', html`${dayAndTime(link.stop.requestedAt)} by ${link.stop.requestedBy}:
                                                                     <span class="${link.stop.accepted ? 'stop-taken' : 'form-error'}">${link.stop.accepted ? 'taken' : 'not taken'} - ${link.stop.answer}</span>`) : nothing}
                        ${by !== null
                              ? kv('Dispute',     `none through ${by}: a wrong value is taken up with ${by}`)
                              : html`
                        ${kv('Dispute link',      link.disputeLink !== null ? html`at <span class="mono">${link.disputeLink}</span>${boundWords(link.bound.disputeLink, link)}` : 'none given: it is disputed at the page')}
                        ${kv('Payment link',      link.paymentLink !== null ? html`at <span class="mono">${link.paymentLink}</span>${boundWords(link.bound.paymentLink, link)}` : 'none given: its price is not bound to it, and what the page took is not compared')}`}
                        ${link.paymentLink !== null ? paymentView(link, link.payment) : nothing}
                        ${link.dispute !== null ? kv('Dispute sent', html`${dayAndTime(link.dispute.requestedAt)} by ${link.dispute.requestedBy}:
                                                                          <span class="${link.dispute.accepted ? 'stop-taken' : 'form-error'}">${link.dispute.accepted ? 'taken' : 'not taken'} - ${link.dispute.answer}</span>`) : nothing}
                    </div>
                    `}

                    ${link.limits.length > 0 ? html`
                        <ul class="live-limits">
                            ${link.limits.map(limit => html`
                                <li class="${limit.reached === true ? 'reached' : limit.reached === false ? 'not-reached' : 'unknown'}">
                                    ${limit.reached === true
                                          ? html`<i class="fa-solid fa-flag-checkered" title="reached"></i>`
                                          : limit.reached === false
                                                ? html`<i class="fa-regular fa-flag" title="not reached"></i>`
                                                : html`<i class="fa-solid fa-question" title="its signed values do not say"></i>`}
                                    <span>Limit ${limitFigure(limit, limit.limit)}</span>
                                    <span class="muted">${limit.value !== null ? limitFigure(limit, limit.value) : 'not measured by the meter'}</span>
                                </li>
                            `)}
                        </ul>
                    ` : nothing}

                    ${link.ending !== null ? endingView(link.ending) : nothing}

                    ${startView(link, link.start)}

                    ${link.wrong !== null ? wrongView(link, link.wrong) : nothing}

                    ${link.end !== null ? endView(link.end) : nothing}

                    ${link.disputeBecause !== null ? disputeView(link) : nothing}

                    ${link.readings.length > 0 ? html`
                        <ul class="live-readings">
                            ${link.readings.map(reading => html`
                                <li class="${reading.holds === true ? 'verified' : reading.holds === false ? 'refused' : 'unchecked'}${reading.signedBy === 'operator' ? ' by-operator' : ''}">
                                    ${reading.holds === true
                                          ? reading.signedBy === 'operator'
                                                ? html`<i class="fa-solid fa-building" title="its operator's: shows how the session goes, counts for nothing"></i>`
                                                : html`<i class="fa-solid fa-check" title="the meter's"></i>`
                                          : reading.holds === false
                                                ? html`<i class="fa-solid fa-xmark" title="a wrong one"></i>`
                                                : html`<i class="fa-solid fa-minus" title="not checked"></i>`}
                                    <span>${dayAndTime(reading.measuredAt)}</span>
                                    <span>${reading.energyKWh !== null ? withUnit(reading.energyKWh, 'kWh', 3) : 'no energy register'}</span>
                                    ${reading.transaction !== null ? html`<span class="muted">${reading.transaction}</span>` : nothing}
                                </li>
                            `)}
                        </ul>
                    ` : nothing}

                    ${station !== undefined ? html`
                    <p class="small muted">
                        The station is offline: nobody reports the session to this phone. What it charged is what the
                        station's meter signs, as the station indicates it while the phone is in reach - each value
                        checked as it comes, with the key the proof of the station gives for the meter, where this phone
                        checked its proof, and against the values before it, and to name the ticket's id. A wrong one
                        stops the session here, and the charge at the station while it is in reach. What the station did
                        not indicate, the bill of ${party ?? 'the e-mobility provider'} says. The documents are kept, each
                        as it came.
                    </p>
                    ` : by !== null ? html`
                    <p class="small muted passed-on">
                        Its operator gave this live link, and ${by} passed it on: the word of neither is anything of it.
                        Every signed value is checked as it comes, with the key the proof of the station gives for the
                        meter, against the values before it, and is to name the token of the start - one of another
                        token, or of none, is of another session. A value between the start and the end may be signed
                        by the operator of the station instead: it shows how the session goes, and counts for nothing.
                        A wrong one stops the session here, and the station through ${by}. A wrong end value stops
                        nothing, and there is no dispute through ${by}: it is taken up there. Until its charge detail
                        record came, what it charged is what the meter signed; the record is checked on its own, once
                        it came. The documents are kept, each as it came.
                    </p>
                    ` : html`
                    <p class="small muted">
                        A key a live link names is no authority, the one the proof of the station gives for the meter
                        is: every signed value is checked with it as it comes, and against the values before it - none
                        measured before the start, the meter counting forwards, nothing after the end. A value between
                        the start and the end may be signed by the operator of the station instead, with the key the
                        proof gives it for its charge transparency records: it shows how the session goes, and counts for
                        nothing - what was charged is what the meter signed at the start and at the end. And where the
                        page gave the reference of the payment it took, it is to name it as what identified the charging:
                        one of another payment, or of none, is of another session. A wrong one stops
                        the session here, and the station through the stop link of the page, where it gave one. A wrong
                        end value stops nothing - nor does none, where the station ended the stream -: like a wrong value
                        before it, it disputes the session through the dispute link of the page, where it gave one. At
                        the end, what the signed values that count say is compared with the limit chosen at the page.
                        The documents are kept, each as it came.
                    </p>
                    `}

                </section>
            `;

        }


        /** How a session followed over its live link ended, against the limit chosen at the page. */
        function endingView(ending: LiveLinkEnding): TemplateResult {

            return html`
                <div class="live-ending ${ending.reason}">
                    ${ending.reason === 'wrong'
                          ? html`<span class="chip bad"><i class="fa-solid fa-xmark"></i> a wrong end value</span>`
                          : ending.reason === 'stopped'
                          ? html`<span class="chip"><i class="fa-solid fa-stop"></i> stopped by this phone</span>`
                          : ending.reason === 'limit'
                                ? html`<span class="chip ok"><i class="fa-solid fa-flag-checkered"></i> at its limit</span>`
                                : ending.reason === 'unknown'
                                      ? html`<span class="chip"><i class="fa-solid fa-question"></i> its limit unknown</span>`
                                      : html`<span class="chip"><i class="fa-solid fa-circle-info"></i> another reason</span>`}
                    <span>${ending.because}</span>
                </div>
            `;

        }


        function startView(link: LiveLinkFollow, start: LiveLinkStartCheck | null): TemplateResult {

            if (start === null)
                return html`<p class="live-start pending">No signed start value came over it yet.</p>`;

            const reading = start.reading;

            return html`
                <div class="live-start ${start.holds === true ? 'verified' : start.holds === false ? 'refused' : 'unchecked'}">
                    ${start.holds === true
                          ? html`<span class="chip ok"><i class="fa-solid fa-check"></i> the meter's</span>`
                          : start.holds === false
                                ? html`<span class="chip bad"><i class="fa-solid fa-xmark"></i> a wrong start value</span>`
                                : html`<span class="chip"><i class="fa-solid fa-question"></i> not checked</span>`}
                    <span>Start value</span>
                    <span>${dayAndTime(reading.measuredAt)}${reading.energyKWh !== null ? `: ${withUnit(reading.energyKWh, 'kWh', 3)}` : ''}</span>
                    ${checkedWith(start)}
                    ${start.error !== null ? html`<div class="small">${start.error}</div>` : nothing}
                    ${start.holds === false && link.refused ? html`
                        <div class="error-box">
                            This phone stopped the session: its signed start meter value is a wrong one. ${stationStopInWords(link)}
                        </div>
                    ` : nothing}
                </div>
            `;

        }


        function wrongView(link: LiveLinkFollow, wrong: LiveLinkWrongValue): TemplateResult {

            return html`
                <div class="live-wrong">
                    <span class="chip bad"><i class="fa-solid fa-xmark"></i> a wrong meter value</span>
                    <span>After the start</span>
                    ${wrong.readings.map(reading => html`
                        <span>${dayAndTime(reading.measuredAt)}${reading.energyKWh !== null ? `: ${withUnit(reading.energyKWh, 'kWh', 3)}` : ''}</span>
                    `)}
                    ${checkedWith(wrong)}
                    ${wrong.error !== null ? html`<div class="small">${wrong.error}</div>` : nothing}
                    <div class="error-box">
                        This phone stopped the session: a signed meter value after its start is a wrong one. ${stationStopInWords(link)}
                    </div>
                </div>
            `;

        }


        /** The signed end value of a live link - the end of the transaction, or all of it -, as it held. */
        function endView(end: LiveLinkEndCheck): TemplateResult {

            return html`
                <div class="live-end ${end.holds === true ? 'verified' : end.holds === false ? 'refused' : 'unchecked'}">
                    ${end.holds === true
                          ? html`<span class="chip ok"><i class="fa-solid fa-check"></i> the meter's</span>`
                          : end.holds === false
                                ? html`<span class="chip bad"><i class="fa-solid fa-xmark"></i> a wrong end value</span>`
                                : html`<span class="chip"><i class="fa-solid fa-question"></i> not checked</span>`}
                    <span>End value</span>
                    ${end.readings.map(reading => html`
                        <span>${dayAndTime(reading.measuredAt)}${reading.energyKWh !== null ? `: ${withUnit(reading.energyKWh, 'kWh', 3)}` : ''}${reading.transaction !== null ? ` (${reading.transaction})` : ''}</span>
                    `)}
                    ${checkedWith(end)}
                    ${end.error !== null ? html`<div class="small">${end.error}</div>` : nothing}
                </div>
            `;

        }


        /** Why this phone disputes a session of a live link, and how - with Dispute again, where the page did not take it. */
        function disputeView(link: LiveLinkFollow): TemplateResult {

            const taken = link.dispute?.accepted === true;

            return html`
                <div class="live-dispute ${taken ? 'taken' : 'open'}">
                    <span class="chip bad"><i class="fa-solid fa-gavel"></i> ${taken ? 'disputed' : 'to dispute'}</span>
                    <span>${link.disputeBecause}</span>
                    <div class="${taken ? 'small' : 'error-box'}">${disputeInWords(link)}</div>
                    ${mayStop && link.dispute !== null && !taken ? html`
                        <div class="form-actions">
                            <button type="button" class="btn dispute" ?disabled=${disputing} @click=${() => void dispute()}>
                                <i class="fa-solid fa-gavel"></i> ${disputing ? 'Disputing ...' : 'Dispute again'}
                            </button>
                            ${disputeFailed !== null ? html`<span class="form-error" role="alert">${disputeFailed}</span>` : nothing}
                        </div>
                    ` : nothing}
                </div>
            `;

        }


        /** The meter and its key a signed value of a live link was checked with - or its operator's key that signed it -, and when. */
        function checkedWith(check: LiveLinkValueCheck): TemplateResult {

            return html`
                <div class="small muted">
                    ${check.meterSerialNumber !== null ? `meter ${check.meterSerialNumber}, ` : ''}${check.signedBy === 'operator' ? `signed by its operator ${check.operatorId ?? ''}, ` : ''}${check.keyId !== null ? html`key <span class="commit">${check.keyId}</span>, ` : nothing}${check.identification !== null ? html`identified by <span class="mono">${check.identification}</span>, ` : nothing}checked ${dayAndTime(check.checkedAt)}
                </div>
            `;

        }


        function meterValueView(value: MeterValueCheck): TemplateResult {

            return html`
                <li class="meter-value ${value.verified ? 'verified' : 'not-verified'}">
                    ${value.verified
                          ? value.signedBy === 'operator'
                                ? html`<span class="chip"><i class="fa-solid fa-building"></i> its operator's</span>`
                                : html`<span class="chip ok"><i class="fa-solid fa-check"></i> the meter's</span>`
                          : html`<span class="chip bad"><i class="fa-solid fa-xmark"></i> ${value.result === null ? 'not checked' : 'not the meter\'s'}</span>`}
                    <span>${value.nature ?? 'Meter value'}</span>
                    ${value.readings.map(reading => html`
                        <span>${dayAndTime(reading.measuredAt)}${reading.energyKWh !== null ? `: ${withUnit(reading.energyKWh, 'kWh', 3)}` : ''}</span>
                    `)}
                    ${value.meterSerialNumber !== null || value.keyId !== null ? html`
                        <div class="small muted">
                            ${value.meterSerialNumber !== null ? `meter ${value.meterSerialNumber}` : ''}
                            ${value.signedBy === 'operator' ? `, signed by its operator ${value.operatorId ?? ''}` : ''}
                            ${value.keyId !== null ? html`, key <span class="commit">${value.keyId}</span>` : nothing}
                            ${value.ofThisStart ? ', identified by this start' : nothing}
                        </div>
                    ` : nothing}
                    ${value.error !== null ? html`<div class="small form-error">${value.error}</div>` : nothing}
                </li>
            `;

        }


        function draw(session: ChargingSession): void {

            const charging  = session.status === 'charging';
            const running   = isRunning(session);

            render(content, html`

                <p class="small"><a href="${toURL('/charging/history')}"><i class="fa-solid fa-arrow-left"></i> Every session</a></p>

                <div class="cards">

                    <section class="card">

                        <h2>
                            <i class="fa-solid fa-bolt"></i> ${session.location.name}
                            <span class="session-status ${sessionStatusClass(session.status)}">${sessionStatusWord(session.status)}</span>
                        </h2>

                        <div class="kv-list">
                            ${kv('Energy',     withUnit(session.energyKWh, 'kWh', 3))}
                            ${session.powerKW !== undefined
                                  ? kv('Power', charging ? withUnit(session.powerKW, 'kW') : 'none - it is over')
                                  : nothing}
                            ${kv('Duration',   duration(session.durationSeconds))}
                            ${kv('Cost',       session.cost.known === false
                                                   ? html`not known <span class="muted">(the map does not know the station: its bill says)</span>`
                                                   : html`${money(session.cost.amount, session.cost.currency)}
                                                    <span class="muted">${session.cost.reported === true
                                                                              ? '(as the operator reports it)'
                                                                              : session.cost.worked !== undefined
                                                                                    ? `(at its tariff${session.cost.tariffId ? ` ${session.cost.tariffId}` : ''}${session.cost.agreed === true ? ', as its operator agreed it' : ''})`
                                                                                    : `(${money(session.cost.pricePerKWh, session.cost.currency)} per kWh)`}</span>`)}
                            ${session.progressPercent !== undefined && session.targetEnergyKWh !== undefined
                                  ? kv('Progress', html`${withUnit(session.progressPercent, '%')} of ${withUnit(session.targetEnergyKWh, 'kWh')}`)
                                  : nothing}
                        </div>

                        ${session.cost.reported !== true && session.cost.worked !== undefined ? costView(session.cost) : nothing}

                        ${charging && session.progressPercent !== undefined ? html`
                            <progress class="session-progress" max="100" .value=${session.progressPercent}
                                      aria-label="How far it has charged"></progress>
                        ` : nothing}

                        ${running && mayStop && (session.liveLink === undefined || session.liveLink.stopLink !== null || session.start !== undefined) ? html`
                            <div class="form-actions">
                                <button type="button" class="btn danger" ?disabled=${stopping} @click=${() => void stop()}>
                                    <i class="fa-solid fa-stop"></i> ${stopping ? 'Stopping ...' : session.liveLink?.stop?.accepted === true ? 'Stop again' : 'Stop charging'}
                                </button>
                                ${failed !== null ? html`<span class="form-error" role="alert">${failed}</span>` : nothing}
                            </div>
                        ` : nothing}

                    </section>

                    <section class="card">

                        <h2><i class="fa-solid fa-charging-station"></i> Where</h2>

                        <div class="kv-list">
                            ${kv('Station',       session.location.name)}
                            ${kv('Address',       `${session.location.address}, ${session.location.city}`)}
                            ${kv('Operator',      session.location.operator)}
                            ${kv('Charge point',  html`<span class="mono">${session.evse.evseId}</span>`)}
                            ${kv('Connector',     session.station !== undefined && session.evse.maxPowerKW === 0
                                                      ? 'not known: the map does not know the station'
                                                      : `${standardWord(session.evse.standard)}, ${session.evse.powerType === 'DC' ? 'DC' : 'AC'}, up to ${withUnit(session.evse.maxPowerKW, 'kW', 0)}`)}
                        </div>

                    </section>

                    <section class="card">

                        <h2><i class="fa-solid fa-clock"></i> When</h2>

                        <div class="kv-list">
                            ${kv('Started',     dayAndTime(session.startedAt))}
                            ${kv('Started by',  session.startedBy)}
                            ${session.chargingSince !== undefined ? kv('Charging since', dayAndTime(session.chargingSince)) : nothing}
                            ${running
                                  ? session.fullAt !== undefined ? kv('Full at', dayAndTime(session.fullAt)) : nothing
                                  : kv('Ended', dayAndTime(session.endedAt ?? session.fullAt ?? ''))}
                            ${session.stoppedBy !== undefined ? kv('Stopped by', session.stoppedBy) : nothing}
                            ${kv('Session',     html`<span class="mono">${session.id}</span>`)}
                        </div>

                        ${!session.simulated && (session.provider !== undefined || session.liveLink !== undefined) ? html`
                            <p class="small muted session-reported">${reportedInWords(session)}</p>
                        ` : nothing}

                        ${session.simulated ? html`
                            <p class="small muted">
                                ${session.start !== undefined
                                      ? 'Started through the e-mobility provider, which countersigned the start. What it charged is simulated: the provider reports nothing of it.'
                                      : `Simulated: ${session.ticket !== undefined
                                                          ? 'the e-mobility provider issued its ticket, and took no start request'
                                                          : 'no e-mobility provider was asked'}, and nothing was charged for real.`}
                            </p>
                        ` : nothing}

                    </section>

                    ${session.liveLink !== undefined ? liveLinkView(session.liveLink, session.station, session.ticket?.party) : nothing}

                    ${session.ticket !== undefined ? html`
                        <section class="card session-ticket">

                            <h2><i class="fa-solid fa-ticket"></i> Charging ticket</h2>

                            <div class="kv-list">
                                ${kv('Ticket',        html`<span class="commit">${session.ticket.id}</span>`)}
                                ${kv('Provider',      session.ticket.party)}
                                ${kv('Good',          `${dayAndTime(session.ticket.notBefore)} until ${dayAndTime(session.ticket.notAfter)}`)}
                                ${kv('Its key',       html`<span class="commit">${session.ticket.keyThumbprint}</span>`)}
                                ${kv('Signed by',     html`<span class="commit">${session.ticket.issuerFingerprint}</span>`)}
                                ${session.ticket.limits !== undefined
                                      ? kv('Limited to', [ session.ticket.limits.kWh     !== undefined ? `${session.ticket.limits.kWh} kWh`             : null,
                                                           session.ticket.limits.minutes !== undefined ? duration(session.ticket.limits.minutes * 60)  : null ].
                                                             filter(part => part !== null).join(', '))
                                      : nothing}
                            </div>

                            ${session.ticketLimits !== undefined && session.ticketLimits.length > 0 ? html`
                                <ul class="live-limits ticket-limits">
                                    ${session.ticketLimits.map(limit => html`
                                        <li class="${limit.kept === true ? 'kept' : limit.kept === false ? 'exceeded' : 'unknown'}">
                                            ${limit.kept === true
                                                  ? html`<i class="fa-solid fa-check" title="kept"></i>`
                                                  : limit.kept === false
                                                        ? html`<i class="fa-solid fa-triangle-exclamation" title="exceeded"></i>`
                                                        : html`<i class="fa-solid fa-question" title="nothing says what was charged"></i>`}
                                            <span>Limit ${ticketLimitFigure(limit, limit.limit)}</span>
                                            <span class="${limit.kept === false ? 'form-error' : 'muted'}">
                                                ${limit.value !== null
                                                      ? `${ticketLimitFigure(limit, limit.value)}${limit.kept === false ? ' - over its limit' : ''}, ${limit.signed ? 'as its meter signed' : 'as reported so far, signed by nobody'}`
                                                      : 'nothing says what was charged'}
                                            </span>
                                        </li>
                                    `)}
                                </ul>
                                <p class="small muted">
                                    The limits are part of the ticket, which the provider signed. Whether the station keeps to
                                    them is up to its operator: this phone compares what was charged with them.
                                </p>
                            ` : nothing}

                            <p class="small muted">
                                A ticket of this start alone, with a key of its own, signed by the provider's ticket issuer
                                and not by this phone's account: a charge point operator learns who pays, and not who
                                charges. The key stays on this phone, to prove what is done with the ticket.
                            </p>

                        </section>
                    ` : nothing}

                    ${session.start !== undefined ? html`
                        <section class="card session-start">

                            <h2><i class="fa-solid fa-file-signature"></i> Start and stop</h2>

                            <div class="kv-list">
                                ${kv('Token',            html`<span class="mono">${session.start.token}</span>`)}
                                ${kv('Reference',        html`<span class="commit">${session.start.authorizationReference}</span>`)}
                                ${kv('Start request',    html`<span class="commit">${session.start.requestDigest}</span>`)}
                                ${kv('Countersigned',    dayAndTime(session.start.countersignedAt))}
                                ${session.start.stopRequestDigest !== undefined ? html`
                                    ${kv('Stop request',  html`<span class="commit">${session.start.stopRequestDigest}</span>`)}
                                    ${kv('Countersigned', dayAndTime(session.start.stopCountersignedAt ?? ''))}
                                ` : nothing}
                            </div>

                            <p class="small muted">
                                Signed on this phone by the ticket's key - this EVSE, this moment, this ticket - and
                                countersigned by the provider, with a token of this start alone: the charge point operator
                                holds both, as proof that the driver asked for exactly this and the provider pays for it.
                                The stop names the start, and is countersigned with the same token.
                            </p>

                        </section>
                    ` : nothing}

                    ${session.check !== undefined ? checkView(session.check, session) : nothing}

                </div>

            `);

        }


        async function stop(): Promise<void> {

            stopping = true;
            failed   = null;

            try
            {
                const stopped = await api.charging.stop(id);

                if (!cancelled)
                    draw(stopped);
            }
            catch (error)
            {
                if (!cancelled)
                    failed = errorMessage(error);
            }
            finally
            {
                stopping = false;
            }

            if (!cancelled)
                await load();

        }


        async function askPayment(): Promise<void> {

            asking     = true;
            askFailed  = null;

            try
            {
                const asked = await api.charging.payment(id);

                if (!cancelled)
                    draw(asked);
            }
            catch (error)
            {
                if (!cancelled)
                    askFailed = errorMessage(error);
            }
            finally
            {
                asking = false;
            }

        }


        async function dispute(): Promise<void> {

            disputing      = true;
            disputeFailed  = null;

            try
            {
                const disputed = await api.charging.dispute(id);

                if (!cancelled)
                    draw(disputed);
            }
            catch (error)
            {
                if (!cancelled)
                    disputeFailed = errorMessage(error);
            }
            finally
            {
                disputing = false;
            }

            if (!cancelled)
                await load();

        }


        async function load(): Promise<void> {

            clearTimeout(timer);

            try
            {

                const session = await api.charging.get(id);

                if (cancelled)
                    return;

                draw(session);

                if (isRunning(session))
                    timer = setTimeout(() => void load(), 2_000);

            }
            catch (error)
            {
                if (!cancelled)
                    render(content, html`
                        <p class="small"><a href="${toURL('/charging/history')}"><i class="fa-solid fa-arrow-left"></i> Every session</a></p>
                        <div class="error-box">The charging session could not be loaded: ${errorMessage(error)}</div>
                    `);
            }

        }


        void load();

        return () => { cancelled = true; clearTimeout(timer); };

    }

};
