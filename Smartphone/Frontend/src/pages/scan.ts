import { api, type ChargingLocation, type EVSE, type LocationCheck } from '../api/client';
import { webPaymentOf, webPaymentWord } from '../map/stations';
import { withHandOverTo } from './handOver';
import { toURL } from '@node/basePath';
import type { Page } from '@node/router';
import { shell } from '@node/shell';
import { errorMessage } from '@node/ui';
import { html, nothing, render, type TemplateResult } from '@node/view';

/** Where the dynamic QR code of a charge point is read in the app, not in the browser. */
export const scanPath = '/charging/scan';


/** The charge point a dynamic QR code names, of the map - or why none. */
export type ReadQRCode =
    | { url: URL; location: ChargingLocation; evse: EVSE; error?: undefined }
    | { error: string };

/** An EVSE ID as it is compared: its letters in capitals, without the asterisks OCPP allows to leave out. */
function evseKey(EVSEId: string): string {
    return EVSEId.replace(/\*/g, '').toUpperCase();
}

/**
 * The charge point the dynamic QR code of a station names (OCPP 2.1, C25): an
 * https URL that the station filled its URL template with, the EVSE ID and a
 * one-time password in it. Where the EVSE ID stands is the operator's own
 * template, so it is looked for in every segment of the path and every value
 * of the query, and must name exactly one charge point of the map.
 */
export function readQRCode(text: string, locations: ChargingLocation[]): ReadQRCode {

    const trimmed = text.trim();

    if (trimmed === '')
        return { error: 'Nothing was read.' };

    let url: URL;

    try
    {
        url = new URL(trimmed);
    }
    catch
    {
        return { error: 'What was read is no URL: the QR code of a charge point is the address of its web payment page.' };
    }

    if (url.protocol !== 'https:')
        return { error: `'${url.origin}' is no https URL, so it is not opened.` };

    const decode = (part: string) => { try { return decodeURIComponent(part); } catch { return part; } };

    const parts  = new Set([ ...url.pathname.split('/').map(decode),
                             ...[ ...url.searchParams.values() ] ].
                               filter(part => part !== '').
                               map(evseKey));

    const found  = locations.flatMap(location => location.evses.
                                                     filter(evse => parts.has(evseKey(evse.evse_id))).
                                                     map(evse => ({ location, evse })));

    if (found.length === 0)
        return { error: `The QR code names no charge point of the map: ${url.host}${url.pathname}.` };

    if (found.length > 1)
        return { error: `The QR code names more than one charge point of the map: ${found.map(one => one.evse.evse_id).join(', ')}.` };

    return { url, ...found[0]! };

}


/** The longer side a frame of the camera is shrunk to before it is read: enough for a QR code held in front of it, and quick on a phone. */
const frameSide = 640;

/** The QR code in what the camera shows now, if one is there. */
export type FrameReader = (video: HTMLVideoElement, canvas: HTMLCanvasElement) => string | null;

/**
 * The reader of the frames of the camera: each frame drawn on a canvas and
 * read by jsQR - in JavaScript, so in every browser that lends a page its
 * camera, Safari on iOS too, not only where the browser has a reader of its
 * own. jsQR is a file of the bundle of its own, fetched only once the camera
 * is started, so a page that never scans loads none of it. A field, so a test
 * may read frames of its own.
 */
export const qrFrames = {

    async reader(): Promise<FrameReader> {

        const { default: jsQR } = await import(/* webpackChunkName: "jsqr" */ 'jsqr');

        return (video, canvas) => {

            const width   = video.videoWidth;
            const height  = video.videoHeight;

            if (width === 0 || height === 0)
                return null;

            const scale   = Math.min(1, frameSide / Math.max(width, height));
            canvas.width  = Math.round(width  * scale);
            canvas.height = Math.round(height * scale);

            const context = canvas.getContext('2d', { willReadFrequently: true });

            if (context === null)
                return null;

            context.drawImage(video, 0, 0, canvas.width, canvas.height);

            const image   = context.getImageData(0, 0, canvas.width, canvas.height);
            const code    = jsQR(image.data, image.width, image.height, { inversionAttempts: 'dontInvert' });

            return code !== null && code.data.trim() !== '' ? code.data : null;

        };

    }

};

/** Whether this browser lends the page a camera: only on https, or on localhost. */
function hasCamera(): boolean {
    return typeof navigator.mediaDevices?.getUserMedia === 'function';
}


/**
 * The dynamic QR code on the display of a charge point, read in the app: it
 * finds the charge point on the map, checks its station as the map does,
 * compares where the code leads with the web payment page the proof of the
 * station names, and only then opens it - told where to hand the session over
 * to this phone, as the map does. Read by the camera where the browser lends
 * the page one, else pasted as text.
 */
export const scanPage: Page = {

    title: 'Scan',

    render({ root, url }) {

        const content = shell(root, {
            active:    '/map',
            title:     'Scan a charge point',
            subtitle:  'The QR code on the display of a charge point, read here: its station checked before its web payment page is opened.'
        });

        let cancelled  = false;
        let text       = '';
        let read:      ReadQRCode | null = null;
        let checked:   LocationCheck | null = null;
        let checking   = false;
        let problem:   string | null = null;
        let scanning   = false;
        let stream:    MediaStream | null = null;

        const camera   = hasCamera();


        function draw(): void {

            render(content, html`

                <section class="card scan-page">

                    <h2><i class="fa-solid fa-qrcode"></i> The QR code of a charge point</h2>

                    ${camera ? html`
                        <p>
                            ${scanning
                                  ? html`<button type="button" class="btn stop-scan" @click=${stopCamera}><i class="fa-solid fa-xmark"></i> Stop the camera</button>`
                                  : html`<button type="button" class="btn primary scan" @click=${() => void startCamera()}><i class="fa-solid fa-camera"></i> Scan with the camera</button>`}
                        </p>
                        <video class="scan-video" ?hidden=${!scanning} playsinline muted></video>
                    ` : html`
                        <p class="small muted">This browser lends the page no camera: paste what the QR code says, or type it.</p>
                    `}

                    <form class="scan-form" @submit=${(event: Event) => { event.preventDefault(); void take(text); }}>
                        <label>
                            What the QR code says:
                            <input name="code" type="text" autocomplete="off" placeholder="https://..."
                                   .value=${text}
                                   @input=${(event: Event) => { text = (event.currentTarget as HTMLInputElement).value; }}>
                        </label>
                        <button type="submit" class="btn read" ?disabled=${checking}><i class="fa-solid fa-magnifying-glass"></i> Find the charge point</button>
                    </form>

                    ${problem !== null ? html`<div class="error-box">${problem}</div>` : nothing}

                    ${read !== null ? resultView(read) : nothing}

                </section>

            `);

        }


        function resultView(found: ReadQRCode): TemplateResult {

            if (found.error !== undefined)
                return html`<div class="error-box scan-error">${found.error}</div>`;

            const { location, evse, url: code } = found;

            return html`

                <div class="kv"><span class="k">Station</span><span class="v">${location.name}, ${location.city}</span></div>
                <div class="kv"><span class="k">Charge point</span><span class="v mono">${evse.evse_id}</span></div>
                <div class="kv"><span class="k">Leads to</span><span class="v mono">${code.host}</span></div>

                ${checking ? html`
                    <div class="station-check small muted"><i class="fa-solid fa-spinner fa-spin"></i> Checking what is signed ...</div>
                ` : checked !== null ? paymentView(location, evse, code, checked) : nothing}

            `;

        }


        /** Whether the QR code leads where the proof of the station says to pay: only then is it opened from here. */
        function paymentView(location: ChargingLocation, evse: EVSE, code: URL, check: LocationCheck): TemplateResult {

            if (!check.verified)
                return html`<div class="error-box scan-unverified">
                                The proofs of ${location.name} do not hold: ${check.stations.map(station => station.error).filter(error => error !== null).join(' ')}
                            </div>`;

            const payment = webPaymentOf(check, evse.evse_id);

            if (payment === null || payment.url === null)
                return html`<div class="error-box scan-no-payment">
                                The proof of the station names no web payment page${payment?.error ? html`: ${payment.error}` : '.'}
                                Where the QR code leads is nobody's word then.
                            </div>`;

            const signed = new URL(payment.url);

            if (signed.host !== code.host)
                return html`<div class="error-box scan-other-host">
                                The QR code leads to <span class="mono">${code.host}</span>, but the web payment page the proof of the station
                                names is at <span class="mono">${signed.host}</span>: it is not opened from here, and a hand-over from
                                <span class="mono">${code.host}</span> would not be taken.
                            </div>
                            <p class="small muted">Pay through the <a href="${toURL('/map')}">map</a>, at the page the proof names.</p>`;

            return html`

                <div class="station-check small">
                    <span class="chip ok"><i class="fa-solid fa-check"></i> signed</span>
                    Its station holds, and the QR code leads to the host of the web payment page ${webPaymentWord(payment.of)}, as its proof says.
                </div>

                <a class="btn primary web-payment" href=${withHandOverTo(code.toString(), url.origin, location.id, evse.uid)}>
                    <i class="fa-solid fa-credit-card"></i> Pay at this charge point
                </a>

                <p class="small muted">
                    Opened at once: its one-time password is good for a few seconds only. Once the session started there, the page
                    sends you back here with its hand-over.
                </p>

            `;

        }


        /** Find the charge point the QR code names, and check its station. */
        async function take(what: string): Promise<void> {

            text     = what;
            problem  = null;
            read     = null;
            checked  = null;
            draw();

            let locations: ChargingLocation[];

            try
            {
                locations = (await api.map.get()).locations;
            }
            catch (error)
            {
                problem = `The charging stations could not be loaded: ${errorMessage(error)}`;
                if (!cancelled) draw();
                return;
            }

            if (cancelled)
                return;

            read = readQRCode(what, locations);

            if (read.error !== undefined) {
                draw();
                return;
            }

            checking = true;
            draw();

            try
            {
                checked = await api.map.check(read.location.id);
            }
            catch (error)
            {
                problem = `What is signed about ${read.location.name} could not be checked: ${errorMessage(error)}`;
            }
            finally
            {
                checking = false;
                if (!cancelled) draw();
            }

        }


        async function startCamera(): Promise<void> {

            if (!camera || scanning)
                return;

            problem = null;

            // Fetched while the camera opens: the file of jsQR, once.
            const reading = qrFrames.reader();
            reading.catch(() => { /* said below, once the camera is open */ });

            try
            {
                stream   = await navigator.mediaDevices.getUserMedia({ video: { facingMode: 'environment' }, audio: false });
            }
            catch (error)
            {
                problem  = `The camera could not be opened: ${errorMessage(error)}`;
                draw();
                return;
            }

            if (cancelled) {
                stopCamera();
                return;
            }

            scanning = true;
            draw();

            const video    = content.querySelector<HTMLVideoElement>('video.scan-video');
            const canvas   = document.createElement('canvas');

            if (video !== null)
                try
                {
                    video.srcObject = stream;
                    await video.play();
                }
                catch
                {
                    // Shown once it plays: read all the same.
                }

            let readFrame: FrameReader;

            try
            {
                readFrame = await reading;
            }
            catch (error)
            {
                problem = `The reader of QR codes could not be loaded: ${errorMessage(error)}. Paste what the QR code says instead.`;
                stopCamera();
                return;
            }

            while (scanning && !cancelled)
            {

                try
                {
                    const code = video !== null ? readFrame(video, canvas) : null;

                    if (code !== null) {
                        stopCamera();
                        await take(code);
                        return;
                    }
                }
                catch
                {
                    // Not a frame yet: the next one.
                }

                await new Promise(resolve => setTimeout(resolve, 250));

            }

        }


        function stopCamera(): void {

            for (const track of stream?.getTracks() ?? [])
                track.stop();

            stream   = null;
            scanning = false;

            if (!cancelled)
                draw();

        }


        draw();

        return () => {
            cancelled = true;
            for (const track of stream?.getTracks() ?? [])
                track.stop();
            stream = null;
        };

    }

};
