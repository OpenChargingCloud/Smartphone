/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of Smartphone <https://github.com/OpenChargingCloud/Smartphone>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.Node.Logging;
using cloud.charging.open.protocols.WWCP.Node.Web;

#endregion

namespace cloud.charging.open.Smartphone
{

    /// <summary>
    /// The JSON API the browser talks to, registered at "/api": what every
    /// node has - see <see cref="NodeHTTPAPI"/> - and the smartphone's map and
    /// charging sessions.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The sign-in, the status and the clock, the configuration, name
    /// resolution and the time servers, the certificate store, the log and the
    /// event stream are the node's, as they are every other kind's.
    /// </para>
    /// <para>
    /// | | |
    /// |---|---|
    /// | <c>GET v1/map</c> | the charging stations, OCPI locations with the status of each EVSE now: the demo stations, or the pools of the roaming network, with the status of their EVSEs as it says it over its WebSocket and <c>"roamingNetwork": { "status" }</c>, whether it is known |
    /// | <c>GET v1/map/locations/{id}/check</c> | the stations of a pool of the roaming network, each proof checked against the identity keys of the trust anchor trusted here, with its tariffs and energy meters and its <c>"webPayment"</c>: the web payment page of its operator, an https URL only |
    /// | <c>GET v1/configuration/map</c>, <c>PUT</c> | where the map takes its stations from: <c>{ "stationsURL" }</c> |
    /// | <c>GET v1/configuration/roamingNetwork</c>, <c>PUT</c> | the roaming network of the map: <c>{ "trustAnchor", "trustedKeys"? }</c>, its QR code, URI or JSON, and the thumbprints of its identity keys to trust |
    /// | <c>GET v1/configuration/roamingNetwork/keyStatement</c> | the key statement of its operator, asked of it now, and how it fares against the keys trusted here |
    /// | <c>PUT v1/configuration/roamingNetwork/trustedKeys/{id}</c>, <c>DELETE</c> | trust one identity key of the trust anchor, or no longer |
    /// | <c>GET v1/charging/sessions</c> | every session, the newest first; <c>?active=true</c> for those still charging |
    /// | <c>POST v1/charging/sessions</c> | <c>{ "locationId", "evseUid" }</c>: start one, 201 and the session - through the e-mobility provider with a <c>"limit"</c>, <c>{ "kWh", "minutes" }</c>, the limits of its charging ticket; with a <c>"liveLink"</c> as well - the https URL of the live link the web payment page of the operator gave, or its document - the session that page started there, followed over its live link; or with the <c>"handOver"</c> the page gave in place of it - the https URL of the document that names its live link, its links, the reference of the payment and the limit, taken from the host of the web payment page the proof of the station names alone |
    /// | <c>GET v1/charging/sessions/{id}</c> | one session, as it is now - at a station of a roaming network with its <c>"check"</c>: its signed meter values and its price |
    /// | <c>POST v1/charging/sessions/{id}/stop</c> | stop one that is still charging |
    /// | <c>POST v1/charging/sessions/{id}/dispute</c> | dispute one the web payment page started, through its dispute link |
    /// | <c>POST v1/charging/sessions/{id}/payment</c> | ask the payment link of one the web payment page started now: its price agreement and its receipt |
    /// | <c>GET v1/provider</c> | the account at the e-mobility provider, without its password and key |
    /// | <c>POST v1/provider/signup</c> | <c>{ "url", "username", "email" }</c>: an account made there, with a password the phone keeps, and an account key |
    /// | <c>POST v1/provider/signin</c> | <c>{ "url", "username", "password" }</c>: an account the driver has there, taken, and an account key |
    /// | <c>POST v1/provider/forget</c> | the account forgotten, its account key taken back there |
    /// | <c>POST v1/provider/offline-tickets</c> | tickets kept for a station offline, as many as the provider's offline profile says; those its status list says were taken back deleted first |
    /// </para>
    /// <para>
    /// No event of its own on the node's stream: that stream is for whoever
    /// may read the log, and a driver need not. The pages ask again instead,
    /// every few seconds while a session is open.
    /// </para>
    /// </remarks>
    public partial class SmartphoneHTTPAPI : NodeHTTPAPI
    {

        #region Properties

        /// <summary>
        /// The smartphone this API speaks for.
        /// </summary>
        public Smartphone  Smartphone  { get; }

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Create and register the JSON API within the given HTTP server.
        /// </summary>
        /// <param name="HTTPServer">The HTTP server.</param>
        /// <param name="Smartphone">The smartphone this API speaks for.</param>
        /// <param name="ExtAPI">The accounts and the groups they are in.</param>
        /// <param name="Log">Everything that happens inside this smartphone.</param>
        /// <param name="APIPath">The root path of the API, the smartphone's own by default.</param>
        /// <param name="Version">The version reported by the status resource.</param>
        public SmartphoneHTTPAPI(HTTPServer  HTTPServer,
                                 Smartphone  Smartphone,
                                 HTTPExtAPI  ExtAPI,
                                 EventLog    Log,
                                 HTTPPath?   APIPath   = null,
                                 String?     Version   = null)

            : base(HTTPServer,
                   Smartphone,
                   ExtAPI,
                   Log,
                   APIPath,
                   Version ?? typeof(SmartphoneHTTPAPI).Assembly.GetName().Version?.ToString(3) ?? "0.0.0")

        {

            this.Smartphone = Smartphone;

            RegisterURLTemplates();

        }

        #endregion


        #region (private) RegisterURLTemplates()

        /// <summary>
        /// What only a smartphone has.
        /// </summary>
        private void RegisterURLTemplates()
        {

            AddHandler(HTTPPath.Root + "v1/map",                              GetMap,                    HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/map/locations/{id}/check",         GetLocationCheck,          HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/configuration/map",                GetMapConfiguration,       HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/configuration/map",                PutMapConfiguration,       HTTPMethod.PUT);

            AddHandler(HTTPPath.Root + "v1/configuration/roamingNetwork",                   GetRoamingNetworkConfiguration,  HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/configuration/roamingNetwork",                   PutRoamingNetworkConfiguration,  HTTPMethod.PUT);
            AddHandler(HTTPPath.Root + "v1/configuration/roamingNetwork/keyStatement",      GetRoamingNetworkKeyStatement,   HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/configuration/roamingNetwork/trustedKeys/{id}",  PutTrustedKey,                   HTTPMethod.PUT);
            AddHandler(HTTPPath.Root + "v1/configuration/roamingNetwork/trustedKeys/{id}",  DeleteTrustedKey,                HTTPMethod.DELETE);

            AddHandler(HTTPPath.Root + "v1/charging/sessions",                GetChargingSessions,       HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/charging/sessions",                PostChargingSession,       HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/charging/sessions/{id}",           GetChargingSession,        HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/charging/sessions/{id}/stop",      PostStopChargingSession,   HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/charging/sessions/{id}/dispute",   PostDisputeChargingSession, HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/charging/sessions/{id}/payment",   PostPaymentChargingSession, HTTPMethod.POST);

            AddHandler(HTTPPath.Root + "v1/provider",                         GetProvider,               HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/provider/signup",                  PostProviderSignUp,        HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/provider/signin",                  PostProviderSignIn,        HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/provider/forget",                  PostProviderForget,        HTTPMethod.POST);
            AddHandler(HTTPPath.Root + "v1/provider/offline-tickets",         PostOfflineTickets,        HTTPMethod.POST);

        }

        #endregion

    }

}
