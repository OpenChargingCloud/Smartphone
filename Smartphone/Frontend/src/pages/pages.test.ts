/**
 * What the smartphone's own pages are held to: what every page of every kind
 * of node is, by the rules of WWCP_Node's test/pages.ts - the map's settings
 * and the e-mobility provider have forms, and the other pages none: the map's
 * search, its choice of a charge point and the live link handed over in a pin
 * are inputs that keep nothing worth asking about. The form of the scan page
 * is none either: what a dynamic QR code says is good for a few seconds, and
 * read again from the display of the charge point.
 *
 * Run with `npm test`. "@node/.." is WWCP_Node/Frontend, where the rules are.
 */

import { everyPageIn } from '@node/../test/pages.ts';


everyPageIn(new URL('./', import.meta.url), {
    withForms: [ 'mapSettings.ts', 'provider.ts' ],
    notDrafts: { 'scan.ts': 'what a dynamic QR code says is good for a few seconds, and read again from the display of the charge point' }
});
