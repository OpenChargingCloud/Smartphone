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

using System.Security.Cryptography;

using Newtonsoft.Json.Linq;

using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.POI;
using org.GraphDefined.Vanaheimr.COSE;

#endregion

namespace cloud.charging.open.Smartphone.Tests
{

    /// <summary>
    /// A roaming network served over HTTP on the loopback, as a hub would:
    /// its operator OCC stating its identity key and certifying its signing
    /// key, attesting its head, and one charging station operator, DE*GEF,
    /// with one pool of an AC and a DC station, each EVSE with its energy
    /// meter and the public key it signs its measurements with, and a price
    /// statement of the DC EVSE.
    /// </summary>
    /// <remarks>
    /// The keys are new for every network: a test that verifies against the
    /// trust anchor of one network and is shown the proof of another sees
    /// what an app would, a proof nobody it trusts attested.
    /// </remarks>
    public sealed class TestRoamingNetwork : IAsyncDisposable
    {

        #region Data

        public static readonly RoamingNetwork_Id           NetworkId   = RoamingNetwork_Id.         Parse("QA");
        public static readonly RoamingNetworkOperator_Id   RNOId       = RoamingNetworkOperator_Id. Parse("OCC");
        public static readonly ChargingStationOperator_Id  GEF         = ChargingStationOperator_Id.Parse("DE*GEF");

        public const String  PoolId      = "DE*GEF*P1";
        public const String  ACStation   = "DE*GEF*S1";
        public const String  DCStation   = "DE*GEF*S2";
        public const String  ACEVSE      = "DE*GEF*E1*1";
        public const String  DCEVSE      = "DE*GEF*E2*1";
        public const String  ACTariff    = "DE*GEF*T_AC";
        public const String  DCTariff    = "DE*GEF*T_DC";

        /// <summary>
        /// The serial number of the energy meter of the DC EVSE.
        /// </summary>
        public const String  DCMeterSerial  = "DC-2026-001";

        /// <summary>
        /// The web payment page of DE*GEF, where a driver pays ad hoc: of the
        /// AC station, which names none of its own, nor does its pool.
        /// </summary>
        public const String  WebPaymentURL    = "https://pay.gef.example/";

        /// <summary>
        /// The web payment page of the DC station, its own.
        /// </summary>
        public const String  DCWebPaymentURL  = "https://pay.gef.example/stations/S2";

        #endregion

        #region Properties

        public HTTPServer                 HTTPServer        { get; }
        public POI_API                    API               { get; }
        public RoamingNetworkHistory      History           { get; }

        /// <summary>
        /// What the operator prints as a QR code: the network, the URL below
        /// which it is served here, and the thumbprint of its identity key.
        /// </summary>
        public RoamingNetworkTrustAnchor  TrustAnchor       { get; }

        /// <summary>
        /// The public keys, DER, the energy meters of the AC and the DC EVSE
        /// sign their measurements with, as Base64.
        /// </summary>
        public String                     ACMeterKey        { get; }
        public String                     DCMeterKey        { get; }

        /// <summary>
        /// The private key the energy meter of the DC EVSE signs with: what a
        /// test signs meter values with as that meter.
        /// </summary>
        public ECPrivateKeyParameters     DCMeter           { get; }

        /// <summary>
        /// The private key of the signing key of DE*GEF for its charge
        /// transparency records: what a test signs meter values with as the
        /// operator, in place of its meter.
        /// </summary>
        public ECPrivateKeyParameters     OperatorRecords   { get; }

        /// <summary>
        /// The private key of the signing key of DE*GEF for its price
        /// statements alone: a key of the operator that signs no records.
        /// </summary>
        public ECPrivateKeyParameters     OperatorPrices    { get; }

        /// <summary>
        /// The private key of the signing key of DE*GEF that names no usage,
        /// and so may sign anything: its price statements, a price agreement,
        /// a receipt of a payment.
        /// </summary>
        public ECPrivateKeyParameters     OperatorSigning   { get; }

        public String                     URL
            => TrustAnchor.URLs[0].ToString();

        #endregion

        #region Constructor(s)

        private TestRoamingNetwork(HTTPServer                 HTTPServer,
                                   POI_API                    API,
                                   RoamingNetworkHistory      History,
                                   RoamingNetworkTrustAnchor  TrustAnchor,
                                   String                     ACMeterKey,
                                   String                     DCMeterKey,
                                   ECPrivateKeyParameters     DCMeter,
                                   ECPrivateKeyParameters     OperatorRecords,
                                   ECPrivateKeyParameters     OperatorPrices,
                                   ECPrivateKeyParameters     OperatorSigning)
        {
            this.HTTPServer       = HTTPServer;
            this.API              = API;
            this.History          = History;
            this.TrustAnchor      = TrustAnchor;
            this.ACMeterKey       = ACMeterKey;
            this.DCMeterKey       = DCMeterKey;
            this.DCMeter          = DCMeter;
            this.OperatorRecords  = OperatorRecords;
            this.OperatorPrices   = OperatorPrices;
            this.OperatorSigning  = OperatorSigning;
        }

        #endregion


        #region (static) Start(Now = null, DCWebPayment = null, DCPrice = null)

        /// <summary>
        /// The network, attested now, served on a free port of the loopback -
        /// the web payment page of its DC station where a test gives one, as
        /// a test CPO serves it, else <see cref="DCWebPaymentURL"/>, and the
        /// elements its ad hoc price statement sets for the DC EVSE, where a
        /// test gives them, else 0.65 a kWh.
        /// </summary>
        public static async Task<TestRoamingNetwork> Start(DateTimeOffset?  Now           = null,
                                                           String?          DCWebPayment  = null,
                                                           JArray?          DCPrice       = null)
        {

            var now          = Now ?? DateTimeOffset.UtcNow;
            var created      = now.AddDays(-1);

            var rnoIdentity  = NewKey("secp521r1");
            var rnoSigning   = NewKey("secp256r1");
            var gefIdentity  = NewKey("secp521r1");
            var gefSigning   = NewKey("secp256r1");
            var acMeter      = NewKey("secp256r1");
            var dcMeter      = NewKey("secp256r1");
            var gefRecords   = NewKey("secp256r1");
            var gefPrices    = NewKey("secp256r1");

            var rnoIdentityKey  = POIPublicKey.From(rnoIdentity);
            var rnoSigningKey   = POIPublicKey.From(rnoSigning);
            var gefSigningKey   = POIPublicKey.From(gefSigning);
            var gefRecordsKey   = POIPublicKey.From(gefRecords, Usages: [ POIKeyUsages.ChargeTransparencyRecords ]);
            var gefPricesKey    = POIPublicKey.From(gefPrices,  Usages: [ POIKeyUsages.PriceStatements ]);

            var keyStatement    = RoamingNetworkKeyStatement.Create(rnoIdentity, COSEAlgorithm.ES512, 1, NetworkId, RNOId, [ rnoIdentityKey ], created, now.AddYears(1));
            var certificate     = RoamingNetworkSigningKeyCertificate.Create(rnoIdentity, COSEAlgorithm.ES512, RNOId, rnoSigningKey, created);

            var acMeterKey      = DER(acMeter);
            var dcMeterKey      = DER(dcMeter);

            var json = new JObject(
                           new JProperty("@id",          NetworkId.ToString()),
                           new JProperty("name",         new JObject(new JProperty("en", "Quality Assurance"))),
                           new JProperty("description",  new JObject(new JProperty("en", "The roaming network of the tests of the smartphone."))),
                           new JProperty("created",      created.ToISO8601()),
                           new JProperty("lastChange",   created.ToISO8601()),
                           new JProperty("operator",     new JObject(
                               new JProperty("@id",                     RNOId.ToString()),
                               new JProperty("name",                    new JObject(new JProperty("en", "Open Charging Cloud"))),
                               new JProperty("created",                 created.ToISO8601()),
                               new JProperty("lastChange",              created.ToISO8601()),
                               new JProperty("identityKeys",            new JArray(rnoIdentityKey.ToJSON(Embedded: true))),
                               new JProperty("signingKeyCertificates",  new JArray(certificate.ToJSON(Embedded: true))),
                               new JProperty("keyStatement",            keyStatement.ToJSON(Embedded: true))
                           )),
                           new JProperty("chargingStationOperators", new JArray(new JObject(
                               new JProperty("@id",           GEF.ToString()),
                               new JProperty("name",          new JObject(new JProperty("en", "GraphDefined Charging"))),
                               new JProperty("created",       created.ToISO8601()),
                               new JProperty("lastChange",    created.ToISO8601()),
                               new JProperty("identityKeys",  new JArray(POIPublicKey.From(gefIdentity).ToJSON(Embedded: true))),
                               // In the order POI holds them in: by their @id.
                               new JProperty("signingKeys",   new JArray(new[] { gefSigningKey, gefRecordsKey, gefPricesKey }.
                                                                             OrderBy(key => key.Id, StringComparer.Ordinal).
                                                                             Select (key => key.ToJSON(Embedded: true)))),
                               new JProperty("webPaymentURL", WebPaymentURL),
                               new JProperty("chargingTariffs", new JArray(
                                   Tariff(ACTariff, "AC", 0.49m, created),
                                   Tariff(DCTariff, "DC", 0.69m, created)
                               )),
                               new JProperty("chargingPools", new JArray(new JObject(
                                   new JProperty("@id",          PoolId),
                                   new JProperty("name",         new JObject(new JProperty("en", "Jena, Paradiesbahnhof"))),
                                   new JProperty("address",      new JObject(
                                       new JProperty("street",       "Am Paradiesbahnhof"),
                                       new JProperty("houseNumber",  "1"),
                                       new JProperty("postalCode",   "07743"),
                                       new JProperty("city",         new JObject(new JProperty("de", "Jena"))),
                                       new JProperty("country",      "DEU")
                                   )),
                                   new JProperty("geoLocation",  new JObject(new JProperty("lat", 50.9221), new JProperty("lng", 11.5852))),
                                   new JProperty("created",      created.ToISO8601()),
                                   new JProperty("lastChange",   created.ToISO8601()),
                                   new JProperty("chargingStations", new JArray(
                                       Station(ACStation, ACEVSE, "AC_ThreePhases", 22000, "IEC_62196_T2",       "SOCKET", ACTariff, "meter-ac-1", "AC-2026-001", acMeterKey, created),
                                       WithWebPayment(Station(DCStation, DCEVSE, "DC", 150000, "IEC_62196_T2_COMBO", "CABLE", DCTariff, "meter-dc-1", DCMeterSerial, dcMeterKey, created), DCWebPayment ?? DCWebPaymentURL)
                                   ))
                               )))
                           )))
                       );

            // Written as POI writes it - its keys embedded, a lastChange beside
            // every created - because a reader takes a version in no other form.
            if (!RoamingNetwork.TryParse(json, out var network, out var error))
                throw new ArgumentException("The roaming network of the tests is no roaming network: " + error);

            var history = RoamingNetworkHistory.Start(network);

            history.AttestationSigners      = [ new RoamingNetworkCommitSigner(rnoSigning, rnoSigningKey.Id, COSEAlgorithm.ES256, RoamingNetworkCommitSignatureRoles.RoamingNetworkOperator) ];
            history.PriceStatementSigners   = [ new RoamingNetworkCommitSigner(gefSigning, gefSigningKey.Id, COSEAlgorithm.ES256, RoamingNetworkCommitSignatureRoles.ChargingStationOperator, GEF.ToString()) ];

            if (!history.TryAttest(out _, out error, now))
                throw new ArgumentException("The head of the roaming network of the tests cannot be attested: " + error);

            // An ad hoc price of the DC EVSE, signed by DE*GEF: a little less
            // than its tariff.
            var prices = new JObject(new JProperty("prices", new JArray(new JObject(
                             new JProperty("chargingTariffId",  DCTariff),
                             new JProperty("elements",          DCPrice ?? new JArray(Element(0.65m)))
                         )))).ToString(Newtonsoft.Json.Formatting.None);

            var result = history.RuntimeStatus.TryUpdate(POIRuntimeStatusKind.PriceStatus, nameof(EVSE), DCEVSE, prices, now.AddSeconds(-1), out _, out error);

            if (result != POIStatusUpdateResult.Updated)
                throw new ArgumentException($"The price of {DCEVSE} was not stated: {result} {error}");

            var httpServer  = new HTTPServer(IPAddress: IPv4Address.Localhost, TCPPort: IPPort.Zero, AutoStart: true);
            var api         = new POI_API(httpServer);

            api.AddRoamingNetworkHistory(history);

            var anchor      = new RoamingNetworkTrustAnchor(NetworkId,
                                                            [ org.GraphDefined.Vanaheimr.Hermod.HTTP.URL.Parse($"http://127.0.0.1:{httpServer.TCPPort}/RNs/{NetworkId}") ],
                                                            [ rnoIdentityKey.Id ]);

            return new TestRoamingNetwork(httpServer, api, history, anchor, acMeterKey, dcMeterKey, dcMeter, gefRecords, gefPrices, gefSigning);

        }

        #endregion


        #region (static) OCMF(Meter, Serial, Identification, Readings)

        /// <summary>
        /// A meter value in OCMF, as an energy meter signs it with the given
        /// key: "OCMF|{payload}|{signature}", its payload naming the meter and
        /// what identified the charging - none, where it is null -, its readings
        /// each of a time, a part of the transaction - "B", "E" - and the energy
        /// register in kWh, its signature ECDSA over the payload, hexadecimal
        /// DER.
        /// </summary>
        public static String OCMF(ECPrivateKeyParameters                                           Meter,
                                  String                                                           Serial,
                                  String?                                                          Identification,
                                  params (DateTimeOffset At, String Transaction, Decimal EnergyKWh)[]  Readings)

            => OCMFOfStatus(Meter, Serial, Identification, "G", Readings);

        #endregion

        #region (static) OCMFOfStatus(Meter, Serial, Identification, Status, Readings)

        /// <summary>
        /// A meter value in OCMF, as <see cref="OCMF"/> - its readings of the
        /// given status ("ST"), as the meter says it: "G" where it is good,
        /// "M" where it was manipulated, ...
        /// </summary>
        public static String OCMFOfStatus(ECPrivateKeyParameters                                           Meter,
                                          String                                                           Serial,
                                          String?                                                          Identification,
                                          String                                                           Status,
                                          params (DateTimeOffset At, String Transaction, Decimal EnergyKWh)[]  Readings)

            => OCMFOf(Meter, Serial, Identification, Status, null, Readings);

        #endregion

        #region (static) OCMFOfErrorFlags(Meter, Serial, Identification, ErrorFlags, Readings)

        /// <summary>
        /// A meter value in OCMF, as <see cref="OCMF"/> - its readings good
        /// ("ST": "G"), and with the given error flags ("EF"), as the meter
        /// flags them: "E" of the energy, "t" of the time.
        /// </summary>
        public static String OCMFOfErrorFlags(ECPrivateKeyParameters                                           Meter,
                                              String                                                           Serial,
                                              String?                                                          Identification,
                                              String                                                           ErrorFlags,
                                              params (DateTimeOffset At, String Transaction, Decimal EnergyKWh)[]  Readings)

            => OCMFOf(Meter, Serial, Identification, "G", ErrorFlags, Readings);

        #endregion

        #region (private static) OCMFOf(Meter, Serial, Identification, Status, ErrorFlags, Readings)

        private static String OCMFOf(ECPrivateKeyParameters                                           Meter,
                                     String                                                           Serial,
                                     String?                                                          Identification,
                                     String                                                           Status,
                                     String?                                                          ErrorFlags,
                                     (DateTimeOffset At, String Transaction, Decimal EnergyKWh)[]     Readings)
        {

            var json = new JObject(
                              new JProperty("FV",  "1.0"),
                              new JProperty("GI",  "GraphDefined GD-DC150"),
                              new JProperty("GS",  DCStation),
                              new JProperty("PG",  "T1"),
                              new JProperty("MV",  "Kernberg DC Metering"),
                              new JProperty("MM",  "KDM-150"),
                              new JProperty("MS",  Serial),
                              new JProperty("IS",  Identification is not null),
                              new JProperty("IT",  Identification is not null ? "UNDEFINED" : "NONE"),
                              new JProperty("RD",  new JArray(Readings.Select(reading => new JObject(
                                  new JProperty("TM",  reading.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss,fff", System.Globalization.CultureInfo.InvariantCulture) + "+0000 S"),
                                  new JProperty("TX",  reading.Transaction),
                                  new JProperty("RV",  reading.EnergyKWh),
                                  new JProperty("RI",  "1-b:1.8.0"),
                                  new JProperty("RU",  "kWh"),
                                  new JProperty("RT",  "DC"),
                                  new JProperty("EF",  ErrorFlags ?? ""),
                                  new JProperty("ST",  Status)
                              ))))
                          );

            // No "ID" at all, where nothing identified the charging.
            if (Identification is not null)
                json.Property("IT")!.AddAfterSelf(new JProperty("ID", Identification));

            var payload = json.ToString(Newtonsoft.Json.Formatting.None);

            var signer = SignerUtilities.GetSigner("SHA-256withECDSA");

            signer.Init(true, Meter);
            signer.BlockUpdate(System.Text.Encoding.UTF8.GetBytes(payload));

            return $"OCMF|{payload}|{{\"SA\":\"ECDSA-secp256r1-SHA256\",\"SD\":\"{Convert.ToHexString(signer.GenerateSignature())}\"}}";

        }

        #endregion

        #region (static) NewMeterKey()

        /// <summary>
        /// A key of P-256 no meter of the network has.
        /// </summary>
        public static ECPrivateKeyParameters NewMeterKey()

            => NewKey("secp256r1");

        #endregion


        #region (private static) WithWebPayment(Station, URL)

        /// <summary>
        /// A station with a web payment page of its own.
        /// </summary>
        private static JObject WithWebPayment(JObject Station, String URL)
        {
            Station.Add(new JProperty("webPaymentURL", URL));
            return Station;
        }

        #endregion

        #region (private static) Station(...) / Tariff(...) / Element(Price)

        private static JObject Station(String          StationId,
                                       String          EVSEId,
                                       String          CurrentType,
                                       Int32           MaxPower,
                                       String          Connector,
                                       String          Format,
                                       String          TariffId,
                                       String          MeterId,
                                       String          Serial,
                                       String          MeterKey,
                                       DateTimeOffset  Created)

            => new (new JProperty("@id",         StationId),
                    new JProperty("created",     Created.ToISO8601()),
                    new JProperty("lastChange",  Created.ToISO8601()),
                    new JProperty("EVSEs",       new JArray(new JObject(
                        new JProperty("@id",                 EVSEId),
                        new JProperty("created",             Created.ToISO8601()),
                        new JProperty("lastChange",          Created.ToISO8601()),
                        new JProperty("currentTypes",        new JArray(CurrentType)),
                        new JProperty("maxPower",            MaxPower),
                        new JProperty("chargingConnectors",  new JArray(new JObject(
                            new JProperty("@id",     "1"),
                            new JProperty("type",    Connector),
                            new JProperty("format",  Format)
                        ))),
                        new JProperty("chargingTariffIds",   new JArray(TariffId)),
                        new JProperty("energyMeter",         new JObject(
                            new JProperty("@id",               MeterId),
                            new JProperty("serialNumber",      Serial),
                            new JProperty("signatureMethods",  new JArray("OCMF")),
                            new JProperty("publicKeys",        new JArray(new MeasurementPublicKey(Convert.FromBase64String(MeterKey)).ToJSON(Embedded: true))),
                            new JProperty("created",           Created.ToISO8601()),
                            new JProperty("lastChange",        Created.ToISO8601())
                        ))
                    ))));

        private static JObject Tariff(String          Id,
                                      String          Name,
                                      Decimal         Price,
                                      DateTimeOffset  Created)

            => new (new JProperty("@id",         Id),
                    new JProperty("name",        new JObject(new JProperty("en", Name))),
                    new JProperty("currency",    "EUR"),
                    new JProperty("elements",    new JArray(Element(Price))),
                    new JProperty("created",     Created.ToISO8601()),
                    new JProperty("lastChange",  Created.ToISO8601()));

        private static JObject Element(Decimal Price)

            => new (new JProperty("priceComponents", new JArray(new JObject(
                        new JProperty("type",      "ENERGY"),
                        new JProperty("price",     Price),
                        new JProperty("stepSize",  1)
                    ))));

        #endregion

        #region (private static) NewKey(Curve) / DER(Key)

        private static ECPrivateKeyParameters NewKey(String Curve)
        {

            var parameters = (Curve == "secp521r1" ? COSECurve.P521 : COSECurve.P256).DomainParameters!;

            return new ECPrivateKeyParameters(new BigInteger(1, RandomNumberGenerator.GetBytes(parameters.N.BitLength / 8 + 8)).Mod(parameters.N.Subtract(BigInteger.One)).Add(BigInteger.One),
                                              parameters);

        }

        /// <summary>
        /// The DER encoded SubjectPublicKeyInfo of the public key of the given
        /// private key, as Base64: what an energy meter names.
        /// </summary>
        private static String DER(ECPrivateKeyParameters Key)

            => Convert.ToBase64String(SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(
                   new ECPublicKeyParameters("EC", Key.Parameters.G.Multiply(Key.D).Normalize(), SecObjectIdentifiers.SecP256r1)
               ).GetDerEncoded());

        #endregion


        public async ValueTask DisposeAsync()
        {
            await API.DisposeAsync();
            await HTTPServer.DisposeAsync();
        }

    }

}
