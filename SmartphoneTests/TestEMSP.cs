/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Newtonsoft.Json.Linq;

using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.X509;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.Smartphone.Provider;
using org.GraphDefined.Vanaheimr.COSE;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

using TicketStatusList = cloud.charging.open.protocols.WWCP.ChargingTickets.TicketStatusList;

#endregion

namespace cloud.charging.open.Smartphone.Tests
{

    /// <summary>
    /// An e-mobility provider on the loopback, as far as a phone asks one: it
    /// signs accounts up and in - with a session in cookies, as Hermod's
    /// HTTPExtAPI does, and no HTTP Basic - certifies account keys from PKCS#10
    /// requests below an account CA, issues charging tickets - checked as the
    /// EMSP checks them, and signed back without the account's signature, with
    /// its ticket issuer's - and countersigns start and stop requests made with
    /// them, as docs/RemoteStartWithChargingTickets.md says, with a token of
    /// each start alone: all of it with the CBOR and COSE of Styx. It starts
    /// nothing anywhere: the charge point operator behind it is what a test
    /// says it reported - a CommandResult, a session, a charge detail record -
    /// and the EMSP tells it, asked for a ticket, as the draft's "After the
    /// start" says.
    /// </summary>
    /// <remarks>
    /// Where told to misbehave, it sends back what a phone has to refuse: a
    /// ticket with the account's signature still in it, or with another
    /// payload; a start countersigned with the token where its signature does
    /// not cover it, by another key than its ticket issuer's, an hour off, or
    /// with the phone's own signature replaced; a stop countersigned with
    /// another token than its start's - or it refuses the start, or knows of
    /// none, as an EMSP from before start requests; or tells of a start with
    /// another token, of a session of another start, or of nothing at all, as
    /// an EMSP from before it told what became of a start.
    /// </remarks>
    public sealed class TestEMSP : IAsyncDisposable
    {

        #region Data

        public const String  Party  = "DE*GDF";

        private readonly HTTPServer                                       server;
        private readonly ECDsa                                            accountCAKey  = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly X509Certificate2                                 accountCA;

        // A ticket issuer of each algorithm, as the EMSP has: the one of the
        // first algorithm it lists signs.
        private readonly SigningKey                                       ecIssuerKey         = SigningKey.New(SigningKey.ES256);
        private readonly X509Certificate2                                 ecIssuer;
        private readonly SigningKey                                       compositeIssuerKey  = SigningKey.New(SigningKey.Composite);
        private readonly X509Certificate2                                 compositeIssuer;

        private readonly ConcurrentDictionary<String, String>             passwords     = new();
        private readonly ConcurrentDictionary<String, String>             sessions      = new();
        private          Int32                                            signIns;
        private readonly ConcurrentDictionary<String, (String Owner, X509Certificate2 Certificate, Boolean Revoked)>  accountKeys  = new();
        private readonly ConcurrentQueue<(String Owner, Byte[] Request, Byte[] Issued)>                             tickets      = new();
        private readonly ConcurrentDictionary<String, String>                                                       ticketIds    = new();
        private readonly ConcurrentDictionary<String, Byte>                                                         nonces       = new();
        private readonly ConcurrentQueue<StartOrStop>                                                               starts       = new();
        private readonly ConcurrentQueue<StartOrStop>                                                               stops        = new();
        private readonly ConcurrentDictionary<String, StartOrStop>                                                  started      = new();
        private readonly ConcurrentDictionary<String, Reported>                                                     reported     = new();
        private          Int32                                                                                      ticketReads;
        private          Int32                                                                                      operatorReads;
        private readonly ConcurrentDictionary<String, (String State, String? Reason)>                               accountStates  = new();
        private readonly ConcurrentDictionary<String, JObject>                                                      accountLimits  = new();
        private readonly ConcurrentDictionary<String, JObject>                                                      accountConditions = new();
        private readonly ConcurrentDictionary<String, DateTimeOffset>                                               ticketExpiry   = new();
        private readonly ConcurrentDictionary<String, (DateTimeOffset At, String By)>                               revokedTickets = new();

        #endregion

        #region Properties

        /// <summary>
        /// Where it is: what a phone is told to sign up at - the port the
        /// operating system gave it as it started.
        /// </summary>
        public String  URL
            => $"http://127.0.0.1:{server.TCPPort}/";

        /// <summary>
        /// How it misbehaves: "keepAccountSignature" or "changePayload" with a
        /// ticket; "takesNoStarts", "refuseStart", "countersignUnprotected",
        /// "countersignWithOtherKey", "countersignAnHourOff" or "replaceOwnSignature"
        /// with a start;
        /// "otherTokenOnStop" with a stop; "reportsNothing", "reportOtherToken",
        /// "reportOtherAuthRef" or "reportsSlowly" - four seconds late - asked
        /// what became of a start; "operatorsWithOtherKid" - each root named by
        /// a "kid" that is not its certificate's -, or "noOperators" - the route
        /// unknown, as an EMSP from before Charging Tickets 0.4, §13 -, asked for
        /// the roots of its CPOs; or not at all.
        /// </summary>
        public String? Misbehave  { get; set; }

        /// <summary>
        /// Whether an account that signs up waits to be let in by the operator,
        /// as with the EMSP's contracts.approveDrivers.
        /// </summary>
        public Boolean ApproveDrivers  { get; set; }

        /// <summary>
        /// The starts it countersigned, the first first.
        /// </summary>
        public IReadOnlyList<StartOrStop> Starts
            => [ .. starts ];

        /// <summary>
        /// The stops it countersigned, the first first.
        /// </summary>
        public IReadOnlyList<StartOrStop> Stops
            => [ .. stops ];

        /// <summary>
        /// The tickets it issued: to whom, the request as it came, the ticket as it went.
        /// </summary>
        public IReadOnlyList<(String Owner, Byte[] Request, Byte[] Issued)> Tickets
            => [ .. tickets ];

        /// <summary>
        /// The account keys it certified: their ids, to whom, and whether taken back.
        /// </summary>
        public IReadOnlyDictionary<String, (String Owner, X509Certificate2 Certificate, Boolean Revoked)> AccountKeys
            => accountKeys;

        /// <summary>
        /// How often somebody signed in, by sign-up or sign-in.
        /// </summary>
        public Int32 SignIns
            => signIns;

        /// <summary>
        /// How often somebody asked what became of the starts of a ticket.
        /// </summary>
        public Int32 TicketReads
            => ticketReads;

        /// <summary>
        /// The signature algorithms it accepts for account keys and ticket keys,
        /// the first first - its ticket issuer is of the first -, as the EMSP's
        /// contracts.signatureAlgorithms: the composite of ML-DSA-44 and Ed25519
        /// alone, as it has it by default. Null, as an EMSP from before version
        /// 3 of the tickets: it lists none, takes tickets of version 2 alone and
        /// keys on P-256 alone.
        /// </summary>
        public IReadOnlyList<String>? Algorithms  { get; set; } = [ SigningKey.Composite.Name ];

        /// <summary>
        /// The offline profile it names in GET /api/v1/tickets, as the EMSP's
        /// contracts.offlineTickets: { "limits", "validityDays", "count",
        /// "notBefore" } - or null, as an EMSP that names none.
        /// </summary>
        public JObject? Offline  { get; set; }

        /// <summary>
        /// The roots of the CPOs it knows, as GET /api/v1/tickets/operators
        /// gives them to the apps of its accounts (Charging Tickets 0.4, §10.2,
        /// §13), as the EMSP does: the "kid" in upper case, with the "subject",
        /// each believed until its "notAfter" - the certificate's own, where
        /// none is given.
        /// </summary>
        public List<(String CPO, X509Certificate2 Root, DateTimeOffset? NotAfter)>  Operators  { get; } = [];

        /// <summary>
        /// How often an app asked for the roots of its CPOs.
        /// </summary>
        public Int32 OperatorReads
            => operatorReads;

        /// <summary>
        /// How long a status list of it is good for.
        /// </summary>
        public TimeSpan StatusLifetime  { get; set; } = TimeSpan.FromDays(1);

        /// <summary>
        /// The certificates of its ticket issuers, the one that signs now first.
        /// </summary>
        public IReadOnlyList<X509Certificate2> IssuerCertificates

            => CurrentIssuer.Certificate == compositeIssuer
                   ? [ compositeIssuer, ecIssuer ]
                   : [ ecIssuer, compositeIssuer ];

        /// <summary>
        /// The certificate of its ticket issuer: of the first algorithm it lists.
        /// </summary>
        public X509Certificate2 Issuer
            => CurrentIssuer.Certificate;

        private (SigningKey Key, X509Certificate2 Certificate) CurrentIssuer

            => Algorithms?.FirstOrDefault() == SigningKey.Composite.Name
                   ? (compositeIssuerKey, compositeIssuer)
                   : (ecIssuerKey,        ecIssuer);

        /// <summary>
        /// Whether it accepts keys of the given algorithm.
        /// </summary>
        private Boolean Accepts(COSEAlgorithm Algorithm)

            => Algorithms is null
                   ? Algorithm == SigningKey.ES256
                   : Algorithms.Contains(Algorithm.Name);

        #endregion

        #region Constructor(s)

        private TestEMSP(HTTPServer Server)
        {

            this.server     = Server;

            this.accountCA  = new CertificateRequest("CN=Account CA of the test EMSP", accountCAKey, HashAlgorithmName.SHA256) {
                                  CertificateExtensions = { new X509BasicConstraintsExtension(true, false, 0, true) }
                              }.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));

            this.ecIssuer         = SelfSigned(ecIssuerKey,        "CN=Ticket issuer of the test EMSP - P-256");
            this.compositeIssuer  = SelfSigned(compositeIssuerKey, "CN=Ticket issuer of the test EMSP - ML-DSA-44-Ed25519");

        }

        /// <summary>
        /// A certificate of the given key, signed by itself.
        /// </summary>
        private static X509Certificate2 SelfSigned(SigningKey Key, String Subject)
        {

            var generator = new X509V3CertificateGenerator();
            generator.SetSerialNumber(new BigInteger(1, RandomNumberGenerator.GetBytes(16)));
            generator.SetIssuerDN    (new X509Name(Subject));
            generator.SetSubjectDN   (new X509Name(Subject));
            generator.SetNotBefore   (DateTime.UtcNow.AddDays(-1));
            generator.SetNotAfter    (DateTime.UtcNow.AddYears(5));
            generator.SetSubjectPublicKeyInfo(SubjectPublicKeyInfo.GetInstance(Key.SubjectPublicKeyInfo));

            return X509CertificateLoader.LoadCertificate(generator.Generate(SignatureFactoryOf(Key.PrivateKey)).GetEncoded());

        }

        private static ISignatureFactory SignatureFactoryOf(AsymmetricKeyParameter PrivateKey)

            => PrivateKey is CompositeMLDsaPrivateKeyParameters composite
                   ? new CompositeMLDsaX509.SignatureFactory(composite)
                   : new Asn1SignatureFactory("SHA256WITHECDSA", PrivateKey);

        #endregion


        #region (static) Start()

        public static async Task<TestEMSP> Start()
        {

            var server  = new HTTPServer(IPAddress: IPv4Address.Localhost, TCPPort: IPPort.Zero);
            var emsp    = new TestEMSP(server);
            var api     = server.AddHTTPAPI(HTTPPath.Root);

            api.AddHandler(HTTPPath.Parse("/ext/auth/signup"),                  request => Task.FromResult(emsp.SignUp(request)),        HTTPMethod.POST);
            api.AddHandler(HTTPPath.Parse("/ext/auth/login"),                   request => Task.FromResult(emsp.SignIn(request)),        HTTPMethod.POST);
            api.AddHandler(HTTPPath.Parse("/api/v1/tickets"),                   request => Task.FromResult(emsp.GetTickets(request)),    HTTPMethod.GET);
            api.AddHandler(HTTPPath.Parse("/api/v1/tickets"),                   request => Task.FromResult(emsp.PostTicket(request)),    HTTPMethod.POST);
            api.AddHandler(HTTPPath.Parse("/api/v1/account-keys"),              request => Task.FromResult(emsp.PostAccountKey(request)), HTTPMethod.POST);
            api.AddHandler(HTTPPath.Parse("/api/v1/account-keys/{id}/revoke"),  request => Task.FromResult(emsp.RevokeKey(request)),     HTTPMethod.POST);
            api.AddHandler(HTTPPath.Parse("/api/v1/tickets/issuers"),           request => Task.FromResult(emsp.GetIssuers(request)),    HTTPMethod.GET);
            api.AddHandler(HTTPPath.Parse("/api/v1/tickets/operators"),         request => Task.FromResult(emsp.GetOperators(request)),  HTTPMethod.GET);
            api.AddHandler(HTTPPath.Parse("/api/v1/tickets/status"),            request => Task.FromResult(emsp.GetStatus(request)),     HTTPMethod.GET);
            api.AddHandler(HTTPPath.Parse("/api/v1/tickets/{id}"),              request => emsp.GetTicketAsync(request),                 HTTPMethod.GET);
            api.AddHandler(HTTPPath.Parse("/api/v1/tickets/{id}/start"),        request => Task.FromResult(emsp.PostStart(request)),     HTTPMethod.POST);
            api.AddHandler(HTTPPath.Parse("/api/v1/tickets/{id}/stop"),         request => Task.FromResult(emsp.PostStop(request)),      HTTPMethod.POST);
            api.AddHandler(HTTPPath.Parse("/api/v1/tickets/{id}/revoke"),       request => Task.FromResult(emsp.PostRevoke(request)),    HTTPMethod.POST);

            await server.Start();

            return emsp;

        }

        #endregion

        #region AccountState(Username, State, Reason) / AccountLimits(Username, Limits) / Revoke(TicketId, By)

        /// <summary>
        /// The account of the given driver "pending", "active" or "suspended",
        /// as the operator of the EMSP decides - suspended, its open tickets are
        /// taken back, as the EMSP has it.
        /// </summary>
        public void AccountState(String Username, String State, String? Reason = null)
        {

            accountStates[Username] = (State, Reason);

            if (State == "suspended")
                foreach (var id in ticketIds.Where(ticket => ticket.Value == Username).Select(ticket => ticket.Key).ToArray())
                    if (!revokedTickets.ContainsKey(id) && ticketExpiry.TryGetValue(id, out var expiry) && expiry > DateTimeOffset.UtcNow)
                        Revoke(id, "operator");

        }

        /// <summary>
        /// The most a ticket of the given driver may promise: maxKW, maxKWh,
        /// maxMinutes, maxValidityDays, maxOpenTickets - each where it is set.
        /// </summary>
        public void AccountLimits(String Username, JObject Limits)

            => accountLimits[Username] = Limits;

        /// <summary>
        /// Where a ticket of the given driver has to say it may be used:
        /// current, countries, cpos, evses - each where it is required. A
        /// ticket has to name each, and allow no more.
        /// </summary>
        public void AccountConditions(String Username, JObject Conditions)

            => accountConditions[Username] = Conditions;

        /// <summary>
        /// A ticket taken back: no start with it any more, and the starts made
        /// with it ended - their tokens blocked.
        /// </summary>
        public void Revoke(String TicketId, String By)
        {

            var now = DateTimeOffset.UtcNow;

            revokedTickets[TicketId.ToLowerInvariant()] = (now, By);

            foreach (var start in reported.Values.Where(start => start.TicketId == TicketId.ToLowerInvariant() && start.State is "sent" or "started"))
            {
                start.State    = "ended";
                start.EndedAt  = now;
            }

        }

        /// <summary>
        /// Every ticket taken back, by its id.
        /// </summary>
        public IReadOnlyDictionary<String, (DateTimeOffset At, String By)> RevokedTickets
            => revokedTickets;

        private String? WhyNotActive(String User)

            => accountStates.TryGetValue(User, out var account)
                   ? account.State switch {
                         "pending"    => "Your account waits for the operator of this EMSP to let it in.",
                         "suspended"  => $"Your account is suspended{(account.Reason is not null ? $": {account.Reason}" : ".")} Ask the operator of this EMSP.",
                         _            => null
                     }
                   : null;

        #endregion

        #region SignedUp(Username, Password) / EndSessions()

        /// <summary>
        /// An account made at it beforehand, as a driver signs up in a browser.
        /// </summary>
        public void SignedUp(String Username, String Password)

            => passwords[Username] = Password;

        /// <summary>
        /// Every session over, as after a restart of the provider.
        /// </summary>
        public void EndSessions()

            => sessions.Clear();

        #endregion

        #region OperatorResult(Token, Result) / OperatorSession(Token, Status, KWh, Cost) / OperatorCDR(Token, KWh, Cost, End) / OperatorPriceAgreement(Token, Agreement)

        /// <summary>
        /// The charge point operator's CommandResult of the start of the given
        /// token - come now, or the given time after the start: anything but
        /// ACCEPTED fails the start, as the EMSP has it.
        /// </summary>
        public void OperatorResult(String Token, String Result, TimeSpan? After = null)
        {

            var start  = reported[Token];
            var at     = After is TimeSpan after ? start.StartedAt + after : DateTimeOffset.UtcNow;

            start.Result = new JObject(
                               new JProperty("result",      Result),
                               new JProperty("message",     new JArray()),
                               new JProperty("receivedAt",  at.ToString("o"))
                           );

            if (Result != "ACCEPTED")
            {
                start.State    = "failed";
                start.EndedAt  = at;
            }

        }

        /// <summary>
        /// The session the charge point operator pushed for the start of the
        /// given token, as OCPI 2.2.1 writes one: its status, what it charged,
        /// and - where said - what that costs with VAT.
        /// </summary>
        public void OperatorSession(String Token, String Status, Decimal KWh, Decimal? Cost = null)
        {

            var start    = reported[Token];
            var session  = new JObject(
                               new JProperty("country_code",             "DE"),
                               new JProperty("party_id",                 "GEF"),
                               new JProperty("id",                       "S-" + Token),
                               new JProperty("start_date_time",          OCPITime(start.StartedAt + TimeSpan.FromSeconds(5))),
                               new JProperty("kwh",                      KWh),
                               new JProperty("cdr_token",                TokenOf(start)),
                               new JProperty("auth_method",              "COMMAND"),
                               new JProperty("authorization_reference",  start.Of.AuthRef),
                               new JProperty("location_id",              "LOC1"),
                               new JProperty("evse_uid",                 "E1"),
                               new JProperty("connector_id",             "1"),
                               new JProperty("currency",                 "EUR"),
                               new JProperty("status",                   Status),
                               new JProperty("last_updated",             OCPITime(DateTimeOffset.UtcNow))
                           );

            if (Cost is Decimal cost)
                session["total_cost"] = PriceOf(cost);

            if (Status == "COMPLETED")
                session["end_date_time"] = OCPITime(DateTimeOffset.UtcNow);

            start.Session = session;

            if (Status is "COMPLETED" or "INVALID" && start.EndedAt is null)
            {
                start.State    = "ended";
                start.EndedAt  = DateTimeOffset.UtcNow;
            }

        }

        /// <summary>
        /// The charge detail record the charge point operator pushed for the
        /// start of the given token, as OCPI 2.2.1 writes one - with signed
        /// meter values, which the phone keeps as they came: the given ones,
        /// or one that is no OCMF document with a signature.
        /// </summary>
        public void OperatorCDR(String Token, Decimal KWh, Decimal Cost, DateTimeOffset End, JArray? SignedValues = null)
        {

            var start = reported[Token];

            start.CDR = new JObject(
                            new JProperty("country_code",             "DE"),
                            new JProperty("party_id",                 "GEF"),
                            new JProperty("id",                       "CDR-" + Token),
                            new JProperty("start_date_time",          OCPITime(start.StartedAt + TimeSpan.FromSeconds(5))),
                            new JProperty("end_date_time",            OCPITime(End)),
                            new JProperty("session_id",               "S-" + Token),
                            new JProperty("cdr_token",                TokenOf(start)),
                            new JProperty("auth_method",              "COMMAND"),
                            new JProperty("authorization_reference",  start.Of.AuthRef),
                            new JProperty("currency",                 "EUR"),
                            new JProperty("total_cost",               PriceOf(Cost)),
                            new JProperty("total_energy",             KWh),
                            new JProperty("total_time",               1.5m),
                            new JProperty("signed_data",              new JObject(
                                new JProperty("encoding_method",  "OCMF"),
                                new JProperty("signed_values",    SignedValues ?? new JArray(
                                    new JObject(
                                        new JProperty("nature",       "End"),
                                        new JProperty("plain_data",   SignedMeterValue),
                                        new JProperty("signed_data",  "MEUCIQDl0Ev9f7A3")
                                    )
                                ))
                            )),
                            new JProperty("last_updated",             OCPITime(DateTimeOffset.UtcNow))
                        );

        }

        /// <summary>
        /// The price agreement the charge point operator signed for the start
        /// of the given token, passed on as it came (WWCP_POI's
        /// SessionPriceAgreement) - in place of one before.
        /// </summary>
        public void OperatorPriceAgreement(String Token, JObject Agreement)

            => reported[Token].PriceAgreement = Agreement;

        /// <summary>
        /// The live link the charge point operator gave for the session of the
        /// start of the given token, passed on as it came: its URL, or its
        /// document - in place of one before.
        /// </summary>
        public void OperatorLiveLink(String Token, JToken LiveLink)

            => reported[Token].LiveLink = LiveLink;

        /// <summary>
        /// The meter value its charge detail records carry, as an OCMF text.
        /// </summary>
        public const String SignedMeterValue = """OCMF|{"FV":"1.0","RD":[{"TM":"2026-10-29T13:30:00,000+0000 S","RV":12.5,"RU":"kWh"}]}""";

        private static String OCPITime(DateTimeOffset Time)
            => Time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

        private static JObject TokenOf(Reported Start)

            => new (
                   new JProperty("country_code",  "DE"),
                   new JProperty("party_id",      "GDF"),
                   new JProperty("uid",           Start.Of.Token),
                   new JProperty("type",          "APP_USER"),
                   new JProperty("contract_id",   Start.Of.Token)
               );

        private static JObject PriceOf(Decimal WithVAT)

            => new (
                   new JProperty("excl_vat",  Math.Round(WithVAT / 1.19m, 2)),
                   new JProperty("incl_vat",  WithVAT)
               );

        #endregion


        #region (private) SignUp(Request)

        private HTTPResponse SignUp(HTTPRequest Request)
        {

            var json      = JObject.Parse(Request.HTTPBodyAsUTF8String ?? "{}");
            var username  = json.Value<String>("username") ?? "";
            var password  = json.Value<String>("password") ?? "";

            if (username.Length == 0 || password.Length < 12 || json.Value<String>("email") is not { Length: > 0 })
                return JSON(Request, HTTPStatusCode.BadRequest, new JObject(new JProperty("error", "A name, an e-mail address and a password of 12 characters at least.")));

            if (!passwords.TryAdd(username, password))
                return JSON(Request, HTTPStatusCode.Conflict, new JObject(new JProperty("error", $"The username '{username}' is taken.")));

            // contracts.approveDrivers: a new account waits to be let in.
            if (ApproveDrivers)
                accountStates[username] = ("pending", null);

            return SignedIn(Request, HTTPStatusCode.Created, username);

        }

        #endregion

        #region (private) SignIn(Request) / SignedIn(Request, Status, User)

        private HTTPResponse SignIn(HTTPRequest Request)
        {

            var json      = JObject.Parse(Request.HTTPBodyAsUTF8String ?? "{}");
            var login     = json.Value<String>("login")    ?? "";
            var password  = json.Value<String>("password") ?? "";

            return passwords.TryGetValue(login, out var kept) && kept == password
                       ? SignedIn(Request, HTTPStatusCode.OK, login)
                       : JSON(Request, HTTPStatusCode.Unauthorized, new JObject(new JProperty("description", "Unknown login or wrong password.")));

        }

        /// <summary>
        /// A session, handed out as Hermod's HTTPExtAPI hands one out: two
        /// cookies, the second the session's token.
        /// </summary>
        private HTTPResponse SignedIn(HTTPRequest Request, HTTPStatusCode Status, String User)
        {

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

            sessions[token] = User;
            Interlocked.Increment(ref signIns);

            return new HTTPResponse.Builder(Request) {
                       HTTPStatusCode  = Status,
                       ContentType     = HTTPContentType.Application.JSON_UTF8,
                       Content         = Encoding.UTF8.GetBytes(new JObject(new JProperty("username", User)).ToString()),
                       SetCookie       = HTTPCookies.Parse($"emsp=login={User}; Path=/",
                                                           $"emspSession={token}; Path=/; HttpOnly"),
                       Connection      = ConnectionType.Close
                   };

        }

        #endregion

        #region (private) GetTickets(Request)

        private HTTPResponse GetTickets(HTTPRequest Request)
        {

            if (WhoIs(Request) is not String user)
                return Unauthorized(Request);

            var now   = DateTimeOffset.UtcNow;
            var issuerPEM = Misbehave == "badIssuerPEM"
                                ? "-----BEGIN CERTIFICATE-----\nnot-a-certificate\n-----END CERTIFICATE-----"
                                : Issuer.ExportCertificatePem();

            var json  = new JObject(
                            new JProperty("party",            Party),
                            new JProperty("maxValidityDays",  30),
                            new JProperty("issuer",           new JObject(new JProperty("pem", issuerPEM))),
                            new JProperty("tickets",          new JArray(
                                ticketIds.Where (ticket => ticket.Value == user).
                                          Select(ticket => {
                                              var revoked = revokedTickets.TryGetValue(ticket.Key, out var by) ? by : ((DateTimeOffset At, String By)?) null;
                                              return new JObject(
                                                         new JProperty("id",         ticket.Key),
                                                         new JProperty("revokedAt",  revoked?.At.ToString("o")),
                                                         new JProperty("revokedBy",  revoked?.By),
                                                         new JProperty("status",     revoked is not null                                                       ? "revoked"
                                                                                   : ticketExpiry.TryGetValue(ticket.Key, out var expiry) && expiry <= now  ? "expired"
                                                                                                                                                             : "valid")
                                                     );
                                          })
                            ))
                        );

            json.Add(new JProperty("offline", Offline));

            // As an EMSP from before version 3, which lists no algorithms.
            if (Algorithms is not null)
                json.Add(new JProperty("algorithms", new JArray(Algorithms)));

            // As an EMSP from before accounts had a state.
            if (Misbehave != "noAccount")
                json.Add(new JProperty("account", new JObject(
                             new JProperty("state",    accountStates.TryGetValue(user, out var account) ? account.State : "active"),
                             new JProperty("reason",   account.Reason),
                             new JProperty("message",  WhyNotActive(user)),
                             new JProperty("limits",   accountLimits.TryGetValue(user, out var limits) ? limits : new JObject()),
                             new JProperty("conditions", accountConditions.TryGetValue(user, out var conditions) ? conditions : new JObject())
                         )));

            return JSON(Request, HTTPStatusCode.OK, json);

        }

        #endregion

        #region StatusList() / (private) GetIssuers(Request) / GetStatus(Request)

        /// <summary>
        /// The status list of its tickets, signed now by the ticket issuer that
        /// signs now - by the other one where it misbehaves so
        /// ("statusOfOtherIssuer"), or of another EMSP ("statusOfOtherEMSP").
        /// </summary>
        public Byte[] StatusList()
        {

            var now      = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var revoked  = revokedTickets.Keys.Where (id => ticketExpiry.TryGetValue(id, out var expiry) && expiry > now).
                                               Select(Convert.FromHexString);

            var list     = new TicketStatusList(Misbehave == "statusOfOtherEMSP" ? "DE*XYZ" : Party,
                                                now,
                                                now + StatusLifetime,
                                                TicketStatusList.Sorted(revoked));

            var (key, certificate) = Misbehave == "statusOfOtherIssuer"
                                         ? (SigningKey.New(SigningKey.ES256), ecIssuer)
                                         : CurrentIssuer;

            return COSESign.Sign(list.Encode(),
                                 key.PrivateKey,
                                 COSEHeaders.Create(key.Algorithm, SHA256.HashData(certificate.RawData)),
                                 BodyProtectedHeader:  new COSEHeaders((CBORValue.FromInt64(3), CBORValue.FromText(TicketStatusList.ContentType))),
                                 CanonicalizePayload:  false).
                            ToByteArray();

        }

        private HTTPResponse GetIssuers(HTTPRequest Request)

            => JSON(Request, HTTPStatusCode.OK, new JObject(
                   new JProperty("emsp",            Party),
                   new JProperty("statusLifetime",  (Int32) StatusLifetime.TotalSeconds),
                   new JProperty("issuers",         new JArray(IssuerCertificates.Select((certificate, index) => new JObject(
                                                        new JProperty("algorithm",  certificate == compositeIssuer ? SigningKey.Composite.Name : SigningKey.ES256.Name),
                                                        new JProperty("kid",        Convert.ToHexString(SHA256.HashData(certificate.RawData))),
                                                        new JProperty("signs",      index == 0),
                                                        new JProperty("subject",    certificate.Subject),
                                                        new JProperty("notAfter",   certificate.NotAfter.ToUniversalTime().ToString("o")),
                                                        new JProperty("pem",        certificate.ExportCertificatePem())
                                                    ))))
               ));

        private HTTPResponse GetOperators(HTTPRequest Request)
        {

            if (WhoIs(Request) is null)
                return Unauthorized(Request);

            if (Misbehave == "noOperators")
                return JSON(Request, HTTPStatusCode.NotFound, new JObject(new JProperty("error", "Not found.")));

            Interlocked.Increment(ref operatorReads);

            return JSON(Request, HTTPStatusCode.OK, new JObject(
                       new JProperty("operators", new JArray(
                           Operators.GroupBy(op => op.CPO).
                                     Select (cpo => new JObject(
                                                        new JProperty("cpo",    cpo.Key),
                                                        new JProperty("roots",  new JArray(cpo.Select(op => new JObject(
                                                            new JProperty("kid",       Misbehave == "operatorsWithOtherKid"
                                                                                           ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
                                                                                           : Convert.ToHexString(SHA256.HashData(op.Root.RawData))),
                                                            new JProperty("subject",   op.Root.Subject),
                                                            new JProperty("notAfter",  (op.NotAfter ?? new DateTimeOffset(op.Root.NotAfter.ToUniversalTime())).ToString("o")),
                                                            new JProperty("pem",       op.Root.ExportCertificatePem())
                                                        ))))
                                                    ))
                       ))
                   ));

        }

        private HTTPResponse GetStatus(HTTPRequest Request)

            => new HTTPResponse.Builder(Request) {
                   HTTPStatusCode  = HTTPStatusCode.OK,
                   ContentType     = HTTPContentType.TryParse("application/cose", out var cose) ? cose : HTTPContentType.Application.OCTETSTREAM,
                   Content         = StatusList(),
                   Connection      = ConnectionType.Close
               };

        #endregion

        #region (private) PostAccountKey(Request) / RevokeKey(Request)

        private HTTPResponse PostAccountKey(HTTPRequest Request)
        {

            if (WhoIs(Request) is not String user)
                return Unauthorized(Request);

            if (WhyNotActive(user) is String notActive)
                return JSON(Request, HTTPStatusCode.Conflict, new JObject(new JProperty("error", notActive)));

            var json = JObject.Parse(Request.HTTPBodyAsUTF8String ?? "{}");

            Pkcs10CertificationRequest csr;
            COSEAlgorithm              algorithm;

            try
            {

                var pem = json.Value<String>("csr") ?? "";
                var fields = PemEncoding.Find(pem);

                csr = new Pkcs10CertificationRequest(Convert.FromBase64String(pem[fields.Base64Data].ToString()));

                // Signed by the key it names - by both halves, for the composite.
                if (CompositeMLDsaX509.TryGetComposite(csr.SignatureAlgorithm, out _))
                {
                    if (!CompositeMLDsaX509.TryVerify(csr, out var composite) || composite.Parameters != CompositeMLDsaParameters.MLDsa44Ed25519)
                        return JSON(Request, HTTPStatusCode.BadRequest, new JObject(new JProperty("error", "The request is not signed by the composite key it names.")));
                    algorithm = SigningKey.Composite;
                }
                else
                {
                    if (csr.GetPublicKey() is not ECPublicKeyParameters { Parameters.Curve.FieldSize: 256 } || !csr.Verify())
                        return JSON(Request, HTTPStatusCode.BadRequest, new JObject(new JProperty("error", "The request is not signed by the key on P-256 it names.")));
                    algorithm = SigningKey.ES256;
                }

            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return JSON(Request, HTTPStatusCode.BadRequest, new JObject(new JProperty("error", "No PKCS#10 request: " + e.Message)));
            }

            if (!Accepts(algorithm))
                return JSON(Request, HTTPStatusCode.BadRequest, new JObject(new JProperty("error", $"This EMSP certifies no account keys of {algorithm.Name}.")));

            var generator    = new X509V3CertificateGenerator();
            generator.SetSerialNumber(new BigInteger(1, RandomNumberGenerator.GetBytes(16)));
            generator.SetIssuerDN    (new X509Name(accountCA.Subject));
            generator.SetSubjectDN   (new X509Name($"CN={user}"));
            generator.SetNotBefore   (DateTime.UtcNow.AddMinutes(-1));
            generator.SetNotAfter    (DateTime.UtcNow.AddYears(2));
            generator.SetSubjectPublicKeyInfo(csr.GetCertificationRequestInfo().SubjectPublicKeyInfo);
            generator.AddExtension   (X509Extensions.KeyUsage, true, new KeyUsage(KeyUsage.DigitalSignature));

            var certified    = X509CertificateLoader.LoadCertificate(
                                   generator.Generate(SignatureFactoryOf(SigningKey.FromPKCS8(accountCAKey.ExportPkcs8PrivateKey()).PrivateKey)).GetEncoded());

            var id           = Convert.ToHexString(SHA256.HashData(certified.RawData));

            accountKeys[id]  = (user, certified, false);

            return JSON(Request, HTTPStatusCode.Created, new JObject(
                       new JProperty("message",             "Certified."),
                       new JProperty("accountCertificate",  new JObject(new JProperty("id", id))),
                       new JProperty("certificate",         certified.ExportCertificatePem()),
                       new JProperty("ca",                  accountCA.ExportCertificatePem())
                   ));

        }

        private HTTPResponse RevokeKey(HTTPRequest Request)
        {

            if (WhoIs(Request) is not String user)
                return Unauthorized(Request);

            var id = Request.ParsedURLParameters.ElementAtOrDefault(0)?.ToUpperInvariant() ?? "";

            if (!accountKeys.TryGetValue(id, out var key) || key.Owner != user)
                return JSON(Request, HTTPStatusCode.NotFound, new JObject(new JProperty("error", $"No account key '{id}' of yours.")));

            accountKeys[id] = key with { Revoked = true };

            return JSON(Request, HTTPStatusCode.OK, new JObject(new JProperty("message", "Taken back.")));

        }

        #endregion

        #region (private) PostTicket(Request)

        private HTTPResponse PostTicket(HTTPRequest Request)
        {

            if (WhoIs(Request) is not String user)
                return Unauthorized(Request);

            if (WhyNotActive(user) is String notActive)
                return Refused(Request, notActive);

            var bytes = Convert.FromBase64String(JObject.Parse(Request.HTTPBodyAsUTF8String ?? "{}").Value<String>("request") ?? "");

            if (!COSESign.TryParse(bytes, out var request, out var error))
                return Refused(Request, "No COSE_Sign: " + error);

            if (request.ProtectedHeader.ContentType?.TryGetText(out var contentType) != true || contentType != ChargingTickets.ContentType)
                return Refused(Request, $"The body's protected header says it is no '{ChargingTickets.ContentType}'.");

            var payload = CBORValue.Parse(request.Payload ?? []);

            CBORValue Of(CBORValue Map, CBORValue Key) => Map.TryGetValue(Key, out var value) ? value : throw new FormatException($"'{Key}' is missing.");

            try
            {

                var version = Of(payload, CBORValue.FromText("typ")).AsText() == ChargingTickets.Type ? Of(payload, CBORValue.FromText("v")).AsInt64() : 0;

                // Version 3 where it lists algorithms, and version 2 there of a
                // key on P-256 where it lists ES256; version 2 alone where it
                // lists none.
                if (Algorithms is null ? version != 2 : version is not (2 or 3))
                    return Refused(Request, $"It is no charging ticket of version {(Algorithms is null ? "2" : "3")}.");

                if (Of(payload, CBORValue.FromText("id")).AsBytes().Length != 16)
                    return Refused(Request, "A ticket's id is 16 bytes.");

                if (Of(payload, CBORValue.FromText("emsp")).AsText() != Party)
                    return Refused(Request, $"The ticket is not for {Party}.");

                var nbf = Of(payload, CBORValue.FromText("nbf")).AsInt64();
                var exp = Of(payload, CBORValue.FromText("exp")).AsInt64();

                if (exp <= nbf || exp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || exp - nbf > 30 * 86400)
                    return Refused(Request, "The ticket is not good for a time this EMSP signs.");

                #region Within the limits of the account

                if (accountLimits.TryGetValue(user, out var most))
                {

                    var limits   = payload.TryGetValue(CBORValue.FromText("limits"), out var map) ? map : (CBORValue?) null;

                    Decimal? Limit(String Name)
                        => limits is CBORValue given && given.TryGetValue(CBORValue.FromText(Name), out var value)
                               ? value.Kind is CBORValueKind.UnsignedInteger or CBORValueKind.NegativeInteger ? value.AsInt64() : (Decimal) value.AsDouble()
                               : null;

                    var problems = new List<String>();

                    if (most.Value<Decimal?>("maxKW")      is Decimal kW      && (Limit("kW")      is not Decimal ticketKW      || ticketKW      > kW))       problems.Add($"{kW} kW at the most");
                    if (most.Value<Decimal?>("maxKWh")     is Decimal kWh     && (Limit("kWh")     is not Decimal ticketKWh     || ticketKWh     > kWh))      problems.Add($"{kWh} kWh at the most");
                    if (most.Value<Decimal?>("maxMinutes") is Decimal minutes && (Limit("minutes") is not Decimal ticketMinutes || ticketMinutes > minutes))  problems.Add($"{minutes} minutes at the most");

                    if (problems.Count > 0)
                        return Refused(Request, $"A ticket of yours promises {String.Join(", ", problems)}.");

                    if (most.Value<Int32?>("maxOpenTickets") is Int32 open &&
                        ticketIds.Count(ticket => ticket.Value == user && !revokedTickets.ContainsKey(ticket.Key) && ticketExpiry.TryGetValue(ticket.Key, out var expiry) && expiry > DateTimeOffset.UtcNow) >= open)
                        return Refused(Request, $"You hold {open} ticket(s) that are not over, and that is as many as you may: take one back, or wait until one is over.");

                }

                #endregion

                #region The conditions: known, and those the account has to say

                var hasConditions  = payload.TryGetValue(CBORValue.FromText("conditions"), out var given);
                var named          = hasConditions
                                         ? given.AsMap().ToDictionary(condition => condition.Key.AsText(), condition => condition.Value)
                                         : [];

                if (hasConditions && named.Count == 0)
                    return Refused(Request, "A ticket's \"conditions\" name one condition at least - or are left out.");

                if (named.Keys.FirstOrDefault(name => name is not ("current" or "countries" or "cpos" or "evses")) is String strange)
                    return Refused(Request, $"The ticket names a condition this EMSP does not know: \"{strange}\".");

                if (accountConditions.TryGetValue(user, out var required))
                    foreach (var (name, value) in required)
                    {

                        if (!named.TryGetValue(name, out var said))
                            return Refused(Request, $"The tickets of this account have to say \"{name}\".");

                        var allowed = value is JArray list ? list.Select(entry => entry.Value<String>()!).ToArray() : [ value!.Value<String>()! ];
                        var saying  = said.Kind == CBORValueKind.Array ? said.AsArray().Select(entry => entry.AsText()).ToArray() : [ said.AsText() ];

                        if (saying.Any(entry => !allowed.Contains(entry)))
                            return Refused(Request, $"The tickets of this account say no more of \"{name}\" than {String.Join(", ", allowed)}.");

                    }

                #endregion

                if (!TryKeyOf(Of(payload, CBORValue.FromText("key")), out var ticketAlgorithm, out var ticketKey, out var unreadable))
                    return Refused(Request, unreadable);

                if (version < 3 && ticketAlgorithm != SigningKey.ES256)
                    return Refused(Request, $"A ticket of version {version} has its key on P-256.");

                if (!Accepts(ticketAlgorithm.Value))
                    return Refused(Request, $"This EMSP accepts no ticket keys of {ticketAlgorithm.Value.Name}.");

                if (request.Signatures.Count != 2)
                    return Refused(Request, "A ticket comes signed twice.");

                var own      = request.Signatures.FirstOrDefault(signature => signature.ProtectedHeader.KeyIdentifier?.AsSpan().SequenceEqual(ChargingTickets.TicketKeyId) == true);
                var account  = request.Signatures.FirstOrDefault(signature => !ReferenceEquals(signature, own));

                if (own is null || account is null)
                    return Refused(Request, "A ticket comes signed by its key (kid \"ticket\", protected) and by an account key.");

                if (!request.Verify(own, ticketKey, out _, ExpectedAlgorithm: ticketAlgorithm))
                    return Refused(Request, "The ticket's own signature is not by its key.");

                var kid = account.ProtectedHeader.KeyIdentifier;

                if (kid is not { Length: 32 } || !accountKeys.TryGetValue(Convert.ToHexString(kid), out var accountKey) || accountKey.Owner != user || accountKey.Revoked)
                    return Refused(Request, "The ticket is not signed by a key of yours.");

                if (!SigningKey.TryPublicKeyOf(accountKey.Certificate, out var accountAlgorithm, out var certified, out _) || !Accepts(accountAlgorithm.Value))
                    return Refused(Request, "The account key is of an algorithm this EMSP no longer accepts.");

                if (!request.Verify(account, certified, out _, ExpectedAlgorithm: accountAlgorithm))
                    return Refused(Request, "The account's signature is not by its key.");

                var (issuerKey, issuer) = CurrentIssuer;
                var issuerKid  = SHA256.HashData(issuer.RawData);
                var keep       = Misbehave == "keepAccountSignature" ? new[] { own, account } : new[] { own };
                var issuePayload = Misbehave == "changePayload"
                                       ? CBORValue.FromMap([ .. payload.AsMap().Select(entry => entry.Key.AsText() == "exp"
                                                                                                    ? new KeyValuePair<CBORValue, CBORValue>(entry.Key, CBORValue.FromInt64(exp + 86400))
                                                                                                    : entry) ]).ToByteArray(CBORWriterOptions.Canonical)
                                       : request.Payload!;

                var issued     = new COSESign(request.ProtectedHeaderBytes, request.UnprotectedHeader, issuePayload, keep, true).
                                     AddSignature(issuerKey.PrivateKey, COSEHeaders.Create(issuerKey.Algorithm, issuerKid)).
                                     ToByteArray();

                tickets.Enqueue((user, bytes, issued));
                ticketIds   [Convert.ToHexStringLower(Of(payload, CBORValue.FromText("id")).AsBytes())] = user;
                ticketExpiry[Convert.ToHexStringLower(Of(payload, CBORValue.FromText("id")).AsBytes())] = DateTimeOffset.FromUnixTimeSeconds(exp);

                return JSON(Request, HTTPStatusCode.Created, new JObject(
                           new JProperty("message",  "Signed."),
                           new JProperty("ticket",   Convert.ToBase64String(issued)),
                           new JProperty("issuer",   Convert.ToHexStringLower(issuerKid))
                       ));

            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or InvalidCastException or CryptographicException)
            {
                return Refused(Request, "It is no charging ticket: " + e.Message);
            }

        }

        #endregion


        #region (private) PostStart(Request) / PostStop(Request)

        /// <summary>
        /// A start request, with the ticket it names: the ticket one this EMSP
        /// issued to whoever asks and good now, the request signed by the
        /// ticket's key alone, near this clock, its nonce new - countersigned,
        /// with a token of this start alone in the protected header.
        /// </summary>
        private HTTPResponse PostStart(HTTPRequest Request)
        {

            if (WhoIs(Request) is not String user)
                return Unauthorized(Request);

            if (Misbehave == "refuseStart")
                return JSON(Request, HTTPStatusCode.Conflict, new JObject(new JProperty("error", "This EMSP is peered with no charge point operator of that EVSE.")));

            // As an EMSP answers that has no such route.
            if (Misbehave == "takesNoStarts")
                return new HTTPResponse.Builder(Request) {
                           HTTPStatusCode  = HTTPStatusCode.NotFound,
                           Connection      = ConnectionType.Close
                       };

            var json = JObject.Parse(Request.HTTPBodyAsUTF8String ?? "{}");

            try
            {

                var ticket   = Convert.FromBase64String(json.Value<String>("ticket")  ?? "");
                var request  = Convert.FromBase64String(json.Value<String>("request") ?? "");

                if (WhyNotActive(user) is String notActive)
                    return JSON(Request, HTTPStatusCode.Conflict, new JObject(new JProperty("error", notActive)));

                if (revokedTickets.ContainsKey((Request.ParsedURLParameters.ElementAtOrDefault(0) ?? "").ToLowerInvariant()))
                    return JSON(Request, HTTPStatusCode.Conflict, new JObject(new JProperty("error", $"The ticket '{Request.ParsedURLParameters.ElementAtOrDefault(0)}' was taken back: no start is made with it.")));

                if (!TryTicketOf(user, Request.ParsedURLParameters.ElementAtOrDefault(0) ?? "", ticket, out var ticketKey, out var refusal))
                    return Refused(Request, refusal);

                {

                    if (!TryRequestOf(request, StartRequests.StartContentType, StartRequests.StartType, ticket, ticketKey, out var start, out var payload, out refusal))
                        return Refused(Request, refusal);

                    if (payload.TryGetValue(CBORValue.FromText("evse"), out var evse) is false || !evse.TryGetText(out var evseId))
                        return Refused(Request, "A start request names its EVSE.");

                    // The conditions of the ticket, at the EVSE: of them, this
                    // EMSP knows the EVSEs - the rest it would ask its CPOs.
                    if (CBORValue.Parse(COSESign.Parse(ticket).Payload ?? []) is var ticketPayload &&
                        ticketPayload.TryGetValue(CBORValue.FromText("conditions"), out var conditions) &&
                        conditions.TryGetValue(CBORValue.FromText("evses"), out var evses) &&
                        !evses.AsArray().Any(entry => entry.AsText() == evseId))
                        return JSON(Request, HTTPStatusCode.Conflict, new JObject(new JProperty("error", $"The ticket charges at {String.Join(", ", evses.AsArray().Select(entry => entry.AsText()))} alone, and not at '{evseId}'.")));

                    var token          = "T-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
                    var authRef        = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                    var countersigned  = Countersign(start, ticketKey, token, authRef);
                    var done           = new StartOrStop(user, request, countersigned, token, authRef);

                    var digest         = Convert.ToHexStringLower(SHA256.HashData(countersigned));

                    starts.Enqueue(done);
                    started[digest] = done;

                    reported[token] = new Reported((Request.ParsedURLParameters.ElementAtOrDefault(0) ?? "").ToLowerInvariant(), digest, done, evseId, DateTimeOffset.UtcNow);

                    return JSON(Request, HTTPStatusCode.OK, new JObject(
                               new JProperty("message",  "Countersigned, and sent to the charge point operator."),
                               new JProperty("request",  Convert.ToBase64String(countersigned)),
                               new JProperty("token",    token),
                               new JProperty("authRef",  authRef)
                           ));

                }

            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or InvalidCastException or CryptographicException)
            {
                return Refused(Request, "No start request with its ticket: " + e.Message);
            }

        }

        /// <summary>
        /// A stop request, with the ticket and the start it names: the start one
        /// this EMSP countersigned for whoever asks, not stopped yet -
        /// countersigned with the token and the reference of that start.
        /// </summary>
        private HTTPResponse PostStop(HTTPRequest Request)
        {

            if (WhoIs(Request) is not String user)
                return Unauthorized(Request);

            var json = JObject.Parse(Request.HTTPBodyAsUTF8String ?? "{}");

            try
            {

                var ticket   = Convert.FromBase64String(json.Value<String>("ticket")  ?? "");
                var start    = Convert.FromBase64String(json.Value<String>("start")   ?? "");
                var request  = Convert.FromBase64String(json.Value<String>("request") ?? "");

                if (!TryTicketOf(user, Request.ParsedURLParameters.ElementAtOrDefault(0) ?? "", ticket, out var ticketKey, out var refusal))
                    return Refused(Request, refusal);

                {

                    var startDigest = SHA256.HashData(start);

                    if (!started.TryGetValue(Convert.ToHexStringLower(startDigest), out var ofStart) || ofStart.Owner != user)
                        return Refused(Request, "This EMSP countersigned no such start of yours.");

                    if (stops.Any(stop => stop.Token == ofStart.Token))
                        return JSON(Request, HTTPStatusCode.Conflict, new JObject(new JProperty("error", $"The session of {ofStart.Token} is stopped already.")));

                    if (!TryRequestOf(request, StartRequests.StopContentType, StartRequests.StopType, ticket, ticketKey, out var stop, out var payload, out refusal))
                        return Refused(Request, refusal);

                    if (!payload.TryGetValue(CBORValue.FromText("start"), out var namedStart) || !namedStart.TryGetBytes(out var named) || !named.AsSpan().SequenceEqual(startDigest))
                        return Refused(Request, "The stop request names another start than the one it came with.");

                    var token          = Misbehave == "otherTokenOnStop" ? "T-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)) : ofStart.Token;
                    var countersigned  = Countersign(stop, ticketKey, token, ofStart.AuthRef);

                    stops.Enqueue(new StartOrStop(user, request, countersigned, token, ofStart.AuthRef));

                    if (reported.TryGetValue(ofStart.Token, out var ofReport) && ofReport.EndedAt is null)
                    {
                        ofReport.State    = "stopped";
                        ofReport.EndedAt  = DateTimeOffset.UtcNow;
                    }

                    return JSON(Request, HTTPStatusCode.OK, new JObject(
                               new JProperty("message",  "Countersigned, and sent to the charge point operator."),
                               new JProperty("request",  Convert.ToBase64String(countersigned))
                           ));

                }

            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or InvalidCastException or CryptographicException)
            {
                return Refused(Request, "No stop request with its ticket and its start: " + e.Message);
            }

        }

        #endregion

        #region (private) GetTicketAsync(Request)

        /// <summary>
        /// What became of the starts made with a ticket this EMSP issued to
        /// whoever asks: its state of each, and what the charge point operator
        /// reported of it - 404 for a ticket of another, as for none.
        /// </summary>
        private async Task<HTTPResponse> GetTicketAsync(HTTPRequest Request)
        {

            if (WhoIs(Request) is not String user)
                return Unauthorized(Request);

            Interlocked.Increment(ref ticketReads);

            if (Misbehave == "reportsSlowly")
                await Task.Delay(TimeSpan.FromSeconds(4));

            // As an EMSP answers that has no such route.
            if (Misbehave == "reportsNothing")
                return new HTTPResponse.Builder(Request) {
                           HTTPStatusCode  = HTTPStatusCode.NotFound,
                           Connection      = ConnectionType.Close
                       };

            var id = (Request.ParsedURLParameters.ElementAtOrDefault(0) ?? "").ToLowerInvariant();

            if (!ticketIds.TryGetValue(id, out var owner) || owner != user)
                return JSON(Request, HTTPStatusCode.NotFound, new JObject(new JProperty("error", $"This EMSP issued you no ticket '{id}'.")));

            return JSON(Request, HTTPStatusCode.OK, new JObject(
                       new JProperty("id",      id),
                       new JProperty("starts",  new JArray(reported.Values.
                                                               Where            (start => start.TicketId == id).
                                                               OrderByDescending(start => start.StartedAt).
                                                               Select           (start => start.ToJSON(Misbehave))))
                   ));

        }

        #endregion

        #region (private) PostRevoke(Request)

        /// <summary>
        /// A ticket taken back by its owner.
        /// </summary>
        private HTTPResponse PostRevoke(HTTPRequest Request)
        {

            if (WhoIs(Request) is not String user)
                return Unauthorized(Request);

            var id = (Request.ParsedURLParameters.ElementAtOrDefault(0) ?? "").ToLowerInvariant();

            if (!ticketIds.TryGetValue(id, out var owner) || owner != user)
                return JSON(Request, HTTPStatusCode.NotFound, new JObject(new JProperty("error", $"This EMSP issued you no ticket '{id}'.")));

            if (revokedTickets.ContainsKey(id))
                return Refused(Request, $"The ticket {id} was taken back already.");

            Revoke(id, user);

            return JSON(Request, HTTPStatusCode.OK, new JObject(new JProperty("message", "The ticket was taken back: no start is made with it any more.")));

        }

        #endregion

        #region (private) TryTicketOf(User, Id, Ticket, out TicketKey, out Refusal)

        /// <summary>
        /// The key of a ticket a request came with: one this EMSP signed as its
        /// ticket issuer, issued to the given user by the given id, and good now.
        /// </summary>
        private Boolean TryTicketOf(String                                   User,
                                    String                                   Id,
                                    Byte[]                                   Ticket,
                                    [NotNullWhen(true)]  out TicketKeyOf?    TicketKey,
                                    [NotNullWhen(false)] out String?         Refusal)
        {

            TicketKey = null;

            if (!COSESign.TryParse(Ticket, out var ticket, out var error))
            {
                Refusal = "The ticket is no COSE_Sign: " + error;
                return false;
            }

            // Signed by any of its ticket issuers, of any algorithm.
            if (!ticket.Signatures.Any(signature => ticket.Verify(signature, ecIssuerKey.PublicKey,        out _, ExpectedAlgorithm: ecIssuerKey.Algorithm) ||
                                                    ticket.Verify(signature, compositeIssuerKey.PublicKey, out _, ExpectedAlgorithm: compositeIssuerKey.Algorithm)))
            {
                Refusal = "The ticket is not signed by this EMSP's ticket issuer.";
                return false;
            }

            var payload = CBORValue.Parse(ticket.Payload ?? []);

            if (!payload.TryGetValue(CBORValue.FromText("id"), out var id) || Convert.ToHexStringLower(id.AsBytes()) != Id.ToLowerInvariant() ||
                !ticketIds.TryGetValue(Id.ToLowerInvariant(), out var owner) || owner != User)
            {
                Refusal = $"This EMSP issued you no ticket '{Id}'.";
                return false;
            }

            if (!payload.TryGetValue(CBORValue.FromText("exp"), out var exp) || exp.AsInt64() <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            {
                Refusal = $"The ticket '{Id}' is good no more.";
                return false;
            }

            payload.TryGetValue(CBORValue.FromText("key"), out var key);

            if (!TryKeyOf(key, out var algorithm, out var publicKey, out Refusal))
                return false;

            TicketKey = new TicketKeyOf(algorithm.Value, publicKey);
            return true;

        }

        #endregion

        #region (private) TryRequestOf(Bytes, ContentType, Type, Ticket, TicketKey, out Request, out Payload, out Refusal)

        /// <summary>
        /// A start or a stop request: of its content type and type, naming the
        /// ticket it came with, signed by the ticket's key alone, near this
        /// clock, and with a nonce never seen before.
        /// </summary>
        private Boolean TryRequestOf(Byte[]                                    Bytes,
                                     String                                    ContentType,
                                     String                                    Type,
                                     Byte[]                                    Ticket,
                                     TicketKeyOf                               TicketKey,
                                     [NotNullWhen(true)]  out COSESign?        Request,
                                     out CBORValue                             Payload,
                                     [NotNullWhen(false)] out String?          Refusal)
        {

            Payload = CBORValue.Null;

            if (!COSESign.TryParse(Bytes, out Request, out var error))
            {
                Refusal = "The request is no COSE_Sign: " + error;
                return false;
            }

            if (Request.ProtectedHeader.ContentType?.TryGetText(out var contentType) != true || contentType != ContentType)
            {
                Refusal = $"The body's protected header says it is no '{ContentType}'.";
                return false;
            }

            Payload = CBORValue.Parse(Request.Payload ?? []);

            if (!Payload.TryGetValue(CBORValue.FromText("typ"), out var typ) || typ.AsText() != Type ||
                !Payload.TryGetValue(CBORValue.FromText("v"),   out var v)   || v.AsInt64()  != StartRequests.Version)
            {
                Refusal = $"It is no {Type} of version 1.";
                return false;
            }

            if (!Payload.TryGetValue(CBORValue.FromText("ticket"), out var named) || !named.AsBytes().AsSpan().SequenceEqual(SHA256.HashData(Ticket)))
            {
                Refusal = "The request names another ticket than the one it came with.";
                return false;
            }

            if (Request.Signatures.Count != 1 || Request.Signatures[0].ProtectedHeader.KeyIdentifier?.AsSpan().SequenceEqual(ChargingTickets.TicketKeyId) != true ||
               !Request.Verify(Request.Signatures[0], TicketKey.Key, out _, ExpectedAlgorithm: TicketKey.Algorithm))
            {
                Refusal = "The request is not signed by the ticket's key, and by nobody else.";
                return false;
            }

            if (!Payload.TryGetValue(CBORValue.FromText("at"), out var at) || Math.Abs(at.AsInt64() - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) > 300)
            {
                Refusal = "The request was made more than five minutes from now.";
                return false;
            }

            if (!Payload.TryGetValue(CBORValue.FromText("nonce"), out var nonce) || nonce.AsBytes().Length != 16 || !nonces.TryAdd(Convert.ToHexString(nonce.AsBytes()), 0))
            {
                Refusal = "The request's nonce is no 16 bytes, or was seen before.";
                return false;
            }

            Refusal = null;
            return true;

        }

        #endregion

        #region (private) Countersign(Request, TicketKey, Token, AuthRef)

        /// <summary>
        /// The request with this EMSP's signature added, the token, the
        /// reference and the time in its protected header - or as told to
        /// misbehave.
        /// </summary>
        private Byte[] Countersign(COSESign     Request,
                                   TicketKeyOf  TicketKey,
                                   String       Token,
                                   String       AuthRef)
        {

            var (issuerKey, issuer) = CurrentIssuer;
            var issuerKid  = SHA256.HashData(issuer.RawData);
            var now        = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (Misbehave == "countersignAnHourOff" ? 3600 : 0);
            var signed     = COSEHeaders.Create(issuerKey.Algorithm, issuerKid).
                                 Set(CBORValue.FromText(StartRequests.TokenLabel),     CBORValue.FromText(Token)).
                                 Set(CBORValue.FromText(StartRequests.AuthRefLabel),   CBORValue.FromText(AuthRef)).
                                 Set(CBORValue.FromText(StartRequests.SignedAtLabel),  CBORValue.FromInt64(now));

            var otherIssuer  = SigningKey.New(issuerKey.Algorithm);
            var otherTicket  = SigningKey.New(TicketKey.Algorithm);

            switch (Misbehave)
            {

                case "countersignUnprotected":
                    return Request.AddSignature(issuerKey.PrivateKey,
                                                COSEHeaders.Create(issuerKey.Algorithm, issuerKid).
                                                    Set(CBORValue.FromText(StartRequests.SignedAtLabel), CBORValue.FromInt64(now)),
                                                COSEHeaders.Empty.
                                                    Set(CBORValue.FromText(StartRequests.TokenLabel),    CBORValue.FromText(Token)).
                                                    Set(CBORValue.FromText(StartRequests.AuthRefLabel),  CBORValue.FromText(AuthRef))).
                                   ToByteArray();

                case "countersignWithOtherKey":
                    return Request.AddSignature(otherIssuer.PrivateKey, signed).ToByteArray();

                case "replaceOwnSignature":
                    return COSESign.Sign(Request.Payload!,
                                         otherTicket.PrivateKey,
                                         COSEHeaders.Create(otherTicket.Algorithm, ChargingTickets.TicketKeyId),
                                         BodyProtectedHeader:  Request.ProtectedHeader,
                                         CanonicalizePayload:  false).
                                   AddSignature(issuerKey.PrivateKey, signed).
                                   ToByteArray();

                default:
                    return Request.AddSignature(issuerKey.PrivateKey, signed).ToByteArray();

            }

        }

        #endregion


        #region (private) WhoIs(Request)

        /// <summary>
        /// Whose session the request carries - and nobody for HTTP Basic, which
        /// an EMSP does not take for an account that signed itself up.
        /// </summary>
        private String? WhoIs(HTTPRequest Request)
        {

            var match = System.Text.RegularExpressions.Regex.Match(Request.GetHeaderField("Cookie") ?? "", @"emspSession=([0-9A-F]+)");

            return match.Success && sessions.TryGetValue(match.Groups[1].Value, out var user)
                       ? user
                       : null;

        }

        #endregion

        #region (private static) JSON(Request, Status, Data) / Refused(Request, Error) / Unauthorized(Request)

        private static HTTPResponse JSON(HTTPRequest Request, HTTPStatusCode Status, JObject Data)

            => new HTTPResponse.Builder(Request) {
                   HTTPStatusCode  = Status,
                   ContentType     = HTTPContentType.Application.JSON_UTF8,
                   Content         = Encoding.UTF8.GetBytes(Data.ToString()),
                   Connection      = ConnectionType.Close
               };

        private static HTTPResponse Refused(HTTPRequest Request, String Error)
            => JSON(Request, HTTPStatusCode.BadRequest, new JObject(new JProperty("error", Error)));

        private static HTTPResponse Unauthorized(HTTPRequest Request)
            => JSON(Request, HTTPStatusCode.Unauthorized, new JObject(new JProperty("error", "Sign in.")));

        #endregion


        #region (private static) TryKeyOf(COSEKey, out Algorithm, out PublicKey, out Refusal)

        /// <summary>
        /// The public key of a ticket, as its payload writes it: the composite
        /// { 1: 7, 3: -58, -1: pub }, or on P-256 { 1: 2, -1: 1, -2: x, -3: y } -
        /// and no private part.
        /// </summary>
        internal static Boolean TryKeyOf(CBORValue                                        COSEKey,
                                        [NotNullWhen(true)]  out COSEAlgorithm?          Algorithm,
                                        [NotNullWhen(true)]  out AsymmetricKeyParameter? PublicKey,
                                        [NotNullWhen(false)] out String?                 Refusal)
        {

            Algorithm  = null;
            PublicKey  = null;

            try
            {

                CBORValue Of(Int64 Label) => COSEKey.TryGetValue(CBORValue.FromInt64(Label), out var value) ? value : throw new FormatException($"The ticket key says no {Label}.");

                if (COSEKey.TryGetValue(CBORValue.FromInt64(-4), out _))
                {
                    Refusal = "The ticket key carries a private part.";
                    return false;
                }

                switch (Of(1).AsInt64())
                {

                    case 7 when Of(3).AsInt64() == SigningKey.Composite.Value:
                        Algorithm  = SigningKey.Composite;
                        PublicKey  = CompositeMLDsaPublicKeyParameters.FromEncoding(CompositeMLDsaParameters.MLDsa44Ed25519, Of(-1).AsBytes());
                        Refusal    = null;
                        return true;

                    case 2 when Of(-1).AsInt64() == 1:
                        var curve  = Org.BouncyCastle.Asn1.Sec.SecNamedCurves.GetByOid(Org.BouncyCastle.Asn1.Sec.SecObjectIdentifiers.SecP256r1);
                        var point  = curve.Curve.CreatePoint(new BigInteger(1, Of(-2).AsBytes()), new BigInteger(1, Of(-3).AsBytes()));
                        Algorithm  = SigningKey.ES256;
                        PublicKey  = new ECPublicKeyParameters("EC", point, Org.BouncyCastle.Asn1.Sec.SecObjectIdentifiers.SecP256r1);
                        Refusal    = null;
                        return true;

                    default:
                        Refusal = "The ticket key is neither the composite of ML-DSA-44 and Ed25519 nor on P-256.";
                        return false;

                }

            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Refusal = "The ticket key cannot be read: " + e.Message;
                return false;
            }

        }

        #endregion


        public async ValueTask DisposeAsync()
        {
            await server.DisposeAsync();
            accountCAKey.Dispose();
        }

    }


    /// <summary>
    /// A start or a stop the test EMSP countersigned: for whom, the request as
    /// it came, as it went, and the token and the reference of its start.
    /// </summary>
    /// <summary>
    /// The public key of a ticket and its algorithm.
    /// </summary>
    public sealed record TicketKeyOf(COSEAlgorithm           Algorithm,
                                     AsymmetricKeyParameter  Key);


    public sealed record StartOrStop(String  Owner,
                                     Byte[]  Request,
                                     Byte[]  Countersigned,
                                     String  Token,
                                     String  AuthRef);


    /// <summary>
    /// A start the test EMSP countersigned, and what became of it as the EMSP
    /// tells it: its state, and what the charge point operator reported.
    /// </summary>
    internal sealed class Reported(String          TicketId,
                                   String          Start,
                                   StartOrStop     Of,
                                   String          EVSE,
                                   DateTimeOffset  StartedAt)
    {

        public String           TicketId    { get; }      = TicketId;
        public String           Start       { get; }      = Start;
        public StartOrStop      Of          { get; }      = Of;
        public String           EVSE        { get; }      = EVSE;
        public DateTimeOffset   StartedAt   { get; }      = StartedAt;
        public String           State       { get; set; } = "started";
        public DateTimeOffset?  EndedAt     { get; set; }
        public JObject?         Result      { get; set; }
        public JObject?         Session     { get; set; }
        public JObject?         CDR         { get; set; }
        public JObject?         PriceAgreement  { get; set; }
        public JToken?          LiveLink        { get; set; }

        /// <summary>
        /// The start as GET /api/v1/tickets/{id} tells it - with another token,
        /// or its session of another start, where told to misbehave.
        /// </summary>
        public JObject ToJSON(String? Misbehave)
        {

            var json = new JObject(
                           new JProperty("start",      Start),
                           new JProperty("token",      Misbehave == "reportOtherToken" ? "T-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)) : Of.Token),
                           new JProperty("authRef",    Of.AuthRef),
                           new JProperty("evse",       EVSE),
                           new JProperty("state",      State),
                           new JProperty("startedAt",  StartedAt.ToString("o")),
                           new JProperty("endedAt",    EndedAt?.ToString("o"))
                       );

            if (Result is not null)
                json["result"] = Result.DeepClone();

            if (Session is not null)
            {

                var session = (JObject) Session.DeepClone();

                if (Misbehave == "reportOtherAuthRef")
                    session["authorization_reference"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

                json["session"] = session;

            }

            if (CDR is not null)
                json["cdr"] = CDR.DeepClone();

            if (PriceAgreement is not null)
                json["priceAgreement"] = PriceAgreement.DeepClone();

            if (LiveLink is not null)
                json["liveLink"] = LiveLink.DeepClone();

            return json;

        }

    }

}
