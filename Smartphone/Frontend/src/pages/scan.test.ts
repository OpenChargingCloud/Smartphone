/**
 * The dynamic QR code of a charge point, read in the app - drawn in a document
 * of happy-dom against a stand-in smartphone: the charge point found on the
 * map, its station checked, and the web payment page opened from here only
 * where the QR code leads to the host the proof of the station names.
 */

import { asked, leave, open, submit, type as typeInto, until, type Asked } from '../../test/smartphone.ts';
import { locationCheck, paradies, roamingMapData, stationCheck } from '../../test/charging.ts';
import type { LocationCheck } from '../api/client.ts';

import { strict as assert }    from 'node:assert';
import { after, describe, it } from 'node:test';

const { readQRCode, scanPage } = await import('./scan.ts');

after(() => leave());


/** The pool with the web payment page of its operator at pay.gef.example in the proof of both stations - or what a test says. */
function signedPayment(url: string | null = 'https://pay.gef.example/stations', verified = true): LocationCheck {
    const check = locationCheck(verified);
    return { ...check, stations: check.stations.map(station => ({ ...station, webPayment: url === null ? null : { url, of: 'chargingStationOperator' as const, error: null } })) };
}

let checkAnswer: LocationCheck = signedPayment();

function smartphone({ method, path }: Asked): unknown {

    if (method === 'GET' && path === '/map')
        return roamingMapData([ paradies() ]);

    if (method === 'GET' && path.startsWith('/map/locations/') && path.endsWith('/check'))
        return checkAnswer;

    return undefined;

}

const qrCode = 'https://pay.gef.example/DE%2AGEF%2AE2%2A1/aHicux89zt2K/v1';

/** The page, with what the QR code says pasted and sent, and what it says of it drawn. */
async function pasted(text: string, drawn: (root: HTMLElement) => boolean): Promise<HTMLElement> {

    const root = await open(scanPage, '/charging/scan', [ 'map:read', 'charging:read', 'charging:run' ],
                            smartphone, root => root.querySelector('form.scan-form') !== null);

    typeInto(root.querySelector<HTMLInputElement>('form.scan-form input[name="code"]')!, text);
    submit(root, 'form.scan-form');

    await until(() => drawn(root), `nothing was said of ${text}`);

    return root;

}


describe('the dynamic QR code of a charge point', () => {

    it('names the charge point of the map whose EVSE ID it has, wherever its template put it', () => {

        const locations = [ paradies() ];

        for (const text of [ qrCode,
                             'https://pay.gef.example/DE*GEF*E2*1/aHicux89zt2K/v1',
                             'https://pay.gef.example/pay?evse=DE*GEF*E2*1&totp=aHicux89zt2K',
                             '  https://pay.gef.example/DEGEFE21/aHicux89zt2K  ' ])
        {
            const read = readQRCode(text, locations);
            assert.equal(read.error, undefined, `${text}: ${read.error}`);
            assert.equal(read.error === undefined && read.evse.uid, 'DE*GEF*E2*1', text);
        }

        for (const [ text, why ] of [ [ '',                                                       /Nothing was read/            ],
                                      [ 'WWCP/TA-2:something',                                    /is no URL/                   ],
                                      [ 'http://pay.gef.example/DE*GEF*E2*1/aHicux89zt2K',        /is no https URL/             ],
                                      [ 'https://pay.gef.example/DE*GEF*E9*1/aHicux89zt2K',       /names no charge point/       ],
                                      [ 'https://pay.gef.example/DE*GEF*E1*1/DE*GEF*E2*1/aHicux', /more than one charge point/ ] ] as const)
        {
            const read = readQRCode(text, locations);
            assert.match(read.error ?? '', why, text);
        }

    });

    it('opens its web payment page from here, told where to hand the session over, where it leads to the host the proof names', async () => {

        checkAnswer = signedPayment();

        const root = await pasted(qrCode, root => root.querySelector('a.web-payment') !== null);

        assert.match(root.textContent!, /Jena, Paradiesbahnhof/);
        assert.match(root.textContent!, /DE\*GEF\*E2\*1/);

        const opened = new URL(root.querySelector<HTMLAnchorElement>('a.web-payment')!.getAttribute('href')!);

        assert.equal(opened.origin + opened.pathname, 'https://pay.gef.example/DE%2AGEF%2AE2%2A1/aHicux89zt2K/v1');

        const to = new URL(opened.searchParams.get('handOverTo')!);

        assert.equal(to.pathname, '/charging/handOver');
        assert.equal(to.searchParams.get('locationId'), 'DE*GEF*P1');
        assert.equal(to.searchParams.get('evseUid'),    'DE*GEF*E2*1');

        assert.ok(asked.some(one => one.path === '/map/locations/DE*GEF*P1/check'), 'the station was not checked');
        assert.ok(!asked.some(one => one.method !== 'GET'), 'something was asked of the smartphone but to look');

    });

    it('opens none that leads elsewhere than the proof of the station says to pay', async () => {

        checkAnswer = signedPayment('https://pay.gef.example/stations');

        const root = await pasted('https://pay.evil.example/DE*GEF*E2*1/aHicux89zt2K/v1', root => root.querySelector('.scan-other-host') !== null);

        assert.match(root.querySelector('.scan-other-host')!.textContent!, /pay\.evil\.example[\s\S]*pay\.gef\.example/);
        assert.equal(root.querySelector('a.web-payment'), null);

    });

    it('opens none of a station whose proofs do not hold, or whose proof names no web payment page', async () => {

        checkAnswer = signedPayment('https://pay.gef.example/stations', false);

        let root = await pasted(qrCode, root => root.querySelector('.scan-unverified') !== null);
        assert.equal(root.querySelector('a.web-payment'), null);

        checkAnswer = signedPayment(null);

        root = await pasted(qrCode, root => root.querySelector('.scan-no-payment') !== null);
        assert.equal(root.querySelector('a.web-payment'), null);

        checkAnswer = signedPayment();

    });

    it('says why it found no charge point, and checks nothing then', async () => {

        const root = await pasted('https://pay.gef.example/DE*GEF*E9*1/aHicux89zt2K', root => root.querySelector('.scan-error') !== null);

        assert.match(root.querySelector('.scan-error')!.textContent!, /names no charge point of the map/);
        assert.ok(!asked.some(one => one.path.endsWith('/check')), 'a station was checked');

    });

    it('reads it with the camera where the browser has a reader of QR codes, and lets the camera go then', async () => {

        const stopped: string[] = [];
        const media   = navigator as unknown as { mediaDevices?: unknown };
        const before  = media.mediaDevices;

        (globalThis as Record<string, unknown>).BarcodeDetector = class {
            constructor(options: { formats: string[] }) { assert.deepEqual(options.formats, [ 'qr_code' ]); }
            async detect(): Promise<{ rawValue: string }[]> { return [ { rawValue: qrCode } ]; }
        };

        Object.defineProperty(navigator, 'mediaDevices', {
            configurable: true,
            value: { getUserMedia: async () => ({ getTracks: () => [ { stop: () => stopped.push('video') } ] }) }
        });

        try
        {

            checkAnswer = signedPayment();

            const root = await open(scanPage, '/charging/scan', [ 'map:read', 'charging:read', 'charging:run' ],
                                    smartphone, root => root.querySelector('button.scan') !== null);

            root.querySelector<HTMLButtonElement>('button.scan')!.click();

            await until(() => root.querySelector('a.web-payment') !== null, 'the QR code the camera saw was not read', 3_000);

            assert.deepEqual(stopped, [ 'video' ]);
            assert.ok(root.querySelector<HTMLVideoElement>('video.scan-video')!.hidden, 'the camera is still shown');

        }
        finally
        {
            delete (globalThis as Record<string, unknown>).BarcodeDetector;
            Object.defineProperty(navigator, 'mediaDevices', { configurable: true, value: before });
        }

    });

    it('offers no camera where the browser reads no QR codes', async () => {

        const root = await open(scanPage, '/charging/scan', [ 'map:read', 'charging:read', 'charging:run' ],
                                smartphone, root => root.querySelector('form.scan-form') !== null);

        assert.equal(root.querySelector('button.scan'), null);
        assert.match(root.textContent!, /reads no QR codes itself/);

    });

});
