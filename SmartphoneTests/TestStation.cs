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
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.X509;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.Smartphone.Provider;
using org.GraphDefined.Vanaheimr.COSE;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

using SharedTicket      = cloud.charging.open.protocols.WWCP.ChargingTickets.ChargingTicket;
using TicketStatusList  = cloud.charging.open.protocols.WWCP.ChargingTickets.TicketStatusList;

#endregion

namespace cloud.charging.open.Smartphone.Tests
{

    /// <summary>
    /// A station offline that takes tickets shown to it, as Charging Tickets
    /// 0.4 says (§10.4 to §10.8): its station key on P-256, certified by a
    /// root of its operator; the ticket issuers and a status list of one EMSP,
    /// as its CSMS gave them; a challenge good once, for one connection; the
    /// cheap checks first, the signatures last; one ticket, one charge.
    /// </summary>
    public sealed class TestStation : ITicketStation
    {

        #region Data

        private readonly ECDsa                     stationKey  = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly ECDsa                     rootKey     = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly X509Certificate2          rootCertificate;
        private readonly X509Certificate2          stationCertificate;
        private readonly List<(AsymmetricKeyParameter Key, COSEAlgorithm Algorithm, Byte[] KeyId)>  issuers  = [];

        private          TicketStatusList?         statusList;
        private          Byte[]?                   challenge;

        private readonly ConcurrentDictionary<String, Byte[]>  started  = new();
        private readonly ConcurrentBag<String>                 stopped  = [];
        private readonly ConcurrentBag<String>                 ended    = [];
        private readonly Channel<Byte[]>                       meter    = Channel.CreateUnbounded<Byte[]>();

        #endregion

        #region Properties

        /// <summary>The station, as it names itself.</summary>
        public String                 Id      { get; } = "DE*GEF*S2";

        /// <summary>Its EVSEs.</summary>
        public IReadOnlyList<String>  EVSEs   { get; set; } = [ "DE*GEF*E2*1", "DE*GEF*E2*2" ];

        /// <summary>Its clock.</summary>
        public DateTimeOffset?        Clock   { get; set; }

        /// <summary>
        /// How it misbehaves: "otherNonce" - its challenge answers another
        /// nonce -, "unsigned" - signed by a key other than its certificate's -,
        /// "silent" - no answer to a ticket -, "nameless" - its challenge
        /// names its key neither by a certificate nor by a "kid" -, or not at
        /// all.
        /// </summary>
        public String?                Misbehave  { get; set; }

        /// <summary>
        /// Whether its station key has its certificate: else it signs its
        /// challenge without "x5chain", naming its key by its "kid", the
        /// SHA-256 of its SubjectPublicKeyInfo, in the unprotected header.
        /// </summary>
        public Boolean                Certified  { get; set; } = true;

        /// <summary>The most energy its operator takes of the EMSP, in kWh.</summary>
        public Decimal?               OperatorMaxKWh  { get; set; }

        /// <summary>The root of its operator, as its operator and an EMSP keep it.</summary>
        public X509Certificate2  RootCertificate
            => rootCertificate;

        /// <summary>The root of its operator, as a phone holds it.</summary>
        public Org.BouncyCastle.X509.X509Certificate  Root
            => new X509CertificateParser().ReadCertificate(rootCertificate.RawData);

        /// <summary>The idTokens it started transactions with: the tickets' ids, in lower case.</summary>
        public IReadOnlyCollection<String>  IdTokens
            => [ .. started.Keys ];

        /// <summary>The start requests it started on, by the tickets' ids.</summary>
        public IReadOnlyDictionary<String, Byte[]>  Started
            => started;

        /// <summary>The tickets whose charges it stopped.</summary>
        public IReadOnlyCollection<String>  Stopped
            => [ .. stopped ];

        /// <summary>The limits of energy of the transactions it started, held to its operator's, by the tickets' ids.</summary>
        public ConcurrentDictionary<String, Decimal?>  LimitsKWh  { get; } = new();

        #endregion

        #region Constructor(s)

        public TestStation()
        {

            this.rootCertificate     = new CertificateRequest("CN=Root of the test CPO DE*GEF", rootKey, HashAlgorithmName.SHA256) {
                                           CertificateExtensions = { new X509BasicConstraintsExtension(true, false, 0, true),
                                                                     new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true) }
                                       }.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));

            this.stationCertificate  = new CertificateRequest($"CN=Station {Id}", stationKey, HashAlgorithmName.SHA256) {
                                           CertificateExtensions = { new X509BasicConstraintsExtension(false, false, 0, true),
                                                                     new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true) }
                                       }.Create(rootCertificate, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2), RandomNumberGenerator.GetBytes(16));

        }

        #endregion


        #region Indicate(SignedValue) / OutOfReach(Problem = null)

        /// <summary>
        /// A signed value of its meter, indicated to the phone.
        /// </summary>
        public void Indicate(String SignedValue)
            => meter.Writer.TryWrite(StationMeterValue.ToBytes(SignedValue));

        /// <summary>
        /// Something indicated that is no signed value.
        /// </summary>
        public void IndicateBytes(Byte[] Bytes)
            => meter.Writer.TryWrite(Bytes);

        /// <summary>
        /// The phone out of reach: nothing indicated any more - the connection
        /// lost, where a problem is given.
        /// </summary>
        public void OutOfReach(String? Problem = null)
            => meter.Writer.TryComplete(Problem is not null ? new IOException(Problem) : null);

        #endregion

        #region MeterValuesAsync(CancellationToken = default)

        public async IAsyncEnumerable<Byte[]> MeterValuesAsync([EnumeratorCancellation] CancellationToken CancellationToken = default)
        {
            await foreach (var value in meter.Reader.ReadAllAsync(CancellationToken))
                yield return value;
        }

        #endregion

        #region End(TicketId)

        /// <summary>
        /// The charge on the given ticket over by itself: unplugged, or its
        /// limit reached.
        /// </summary>
        public void End(String TicketId)
            => ended.Add(TicketId);

        #endregion

        #region SetTicketIssuers(Certificates) / SetTicketStatus(Signed)

        /// <summary>
        /// The ticket issuers of the EMSP, as its CSMS gives them.
        /// </summary>
        public void SetTicketIssuers(IEnumerable<X509Certificate2> Certificates)
        {

            issuers.Clear();

            foreach (var certificate in Certificates)
                if (SigningKey.TryPublicKeyOf(certificate, out var algorithm, out var key, out _))
                    issuers.Add((key, algorithm.Value, SHA256.HashData(certificate.RawData)));

        }

        /// <summary>
        /// A status list, as its CSMS gives it: checked when given, and held
        /// where it is newer than the one held.
        /// </summary>
        public Boolean SetTicketStatus(Byte[] Signed)
        {

            if (!TicketStatusList.TryVerify(Signed, issuers, out var list, out _))
                return false;

            if (statusList is not null && list.IssuedAt <= statusList.IssuedAt)
                return false;

            statusList = list;
            return true;

        }

        #endregion

        #region ChallengeAsync(Nonce, CancellationToken)

        public Task<Byte[]> ChallengeAsync(Byte[]             Nonce,
                                           CancellationToken  CancellationToken = default)
        {

            challenge = RandomNumberGenerator.GetBytes(16);

            var payload = CBORValue.FromMap([
                              new (CBORValue.FromText("typ"),        CBORValue.FromText(StationChallenge.Type)),
                              new (CBORValue.FromText("v"),          CBORValue.FromInt64(StationChallenge.Version)),
                              new (CBORValue.FromText("station"),    CBORValue.FromText(Id)),
                              new (CBORValue.FromText("evses"),      CBORValue.FromArray(EVSEs.Select(CBORValue.FromText))),
                              new (CBORValue.FromText("at"),         CBORValue.FromInt64(Now.ToUnixTimeSeconds())),
                              new (CBORValue.FromText("nonce"),      CBORValue.FromBytes(Misbehave == "otherNonce" ? RandomNumberGenerator.GetBytes(16) : Nonce)),
                              new (CBORValue.FromText("challenge"),  CBORValue.FromBytes(challenge))
                          ]).ToByteArray(CBORWriterOptions.Canonical);

            var parser  = new X509CertificateParser();
            var chain   = new COSECertificateChain([ parser.ReadCertificate(stationCertificate.RawData),
                                                     parser.ReadCertificate(rootCertificate.   RawData) ]);

            var signer  = Misbehave == "unsigned"
                              ? ECDsa.Create(ECCurve.NamedCurves.nistP256)
                              : stationKey;

            if (!Certified || Misbehave == "nameless")
                return Task.FromResult(COSESign1.Sign(payload,
                                                      ChargingTickets.PrivateKeyOf(signer),
                                                      new COSEHeaders((CBORValue.FromInt64(1), CBORValue.FromInt64(SigningKey.ES256.Value))),
                                                      Misbehave == "nameless" ? null : COSEHeaders.Create(KeyIdentifier: SHA256.HashData(stationKey.ExportSubjectPublicKeyInfo())),
                                                      CanonicalizePayload: false).
                                                 ToByteArray());

            return Task.FromResult(COSESign1.Sign(payload,
                                                  ChargingTickets.PrivateKeyOf(signer),
                                                  new COSEHeaders((CBORValue.FromInt64(1), CBORValue.FromInt64(SigningKey.ES256.Value)),
                                                                  (COSEHeaderLabel.X5Chain, chain.ToCBOR())),
                                                  CanonicalizePayload: false).
                                             ToByteArray());

        }

        #endregion

        #region SendAsync(Map, CancellationToken)

        public Task<Byte[]> SendAsync(Byte[]             Map,
                                      CancellationToken  CancellationToken = default)
        {

            if (Misbehave == "silent")
                throw new IOException("The phone was taken away.");

            // A challenge is good once: dropped after a start or an error.
            var given = challenge;
            challenge = null;

            return Task.FromResult(Check(Map, given).ToBytes());

        }

        #endregion


        #region (private) Now / Check(Map, Challenge)

        private DateTimeOffset Now
            => Clock ?? DateTimeOffset.UtcNow;

        private StationAnswer Check(Byte[] Map, Byte[]? Challenge)
        {

            var stop = StationTransfer.TryRead(Map, out _, out var asked, out _) && asked == StationTransfer.Stop;

            StationAnswer No(String Reason) => new (false, Reason, Kind: stop ? StationTransfer.Stop : StationTransfer.Start);

            if (!StationTransfer.TryRead(Map, out var ticketBytes, out var kind, out var requestBytes))
                return No("BadStartRequest");

            if (!COSESign.TryParse(requestBytes, out var request, out _) || request.Payload is null)
                return No("BadStartRequest");

            var requestPayload = CBORValue.Parse(request.Payload);

            CBORValue? Field(String Key)
                => requestPayload.TryGetValue(CBORValue.FromText(Key), out var value) ? value : (CBORValue?) null;

            // The cheap checks first: the challenge, the list, the id, the limits.
            if (Challenge is null || Field("challenge")?.TryGetBytes(out var named) != true || !named.AsSpan().SequenceEqual(Challenge))
                return No("BadChallenge");

            if (statusList is null || Now < statusList.IssuedAt || Now >= statusList.NotAfter)
                return No("NoStatusList");

            if (!COSESign.TryParse(ticketBytes, out var ticket, out _) || ticket.Payload is null ||
                !SharedTicket.TryDecode(ticket.Payload, out var decoded, out _) || decoded.EMSP != statusList.EMSP)
                return No("BadSignature");

            var id = Convert.ToHexStringLower(decoded.Id);

            if (kind == StationTransfer.Stop)
                return CheckStop(id, ticket, ticketBytes, decoded, request, Field);

            if (statusList.IsRevoked(decoded.Id))
                return No("Revoked");

            if (started.ContainsKey(id))
                return No("AlreadyUsed");

            if (Now < decoded.NotBefore || Now >= decoded.NotAfter)
                return No("NotValidNow");

            if (decoded.MaxKWh is null && decoded.MaxMinutes is null)
                return No("NoLimits");

            if (decoded.Conditions?.EVSEs is IEnumerable<String> evses && !evses.Contains(Field("evse")?.AsText()))
                return No("ConditionNotMet");

            if (Field("typ")?.AsText() != "StartRequest" || Field("v")?.AsInt64() != 2 ||
                Field("ticket")?.TryGetBytes(out var digest) != true || !digest.AsSpan().SequenceEqual(SHA256.HashData(ticketBytes)) ||
                Field("evse")?.AsText() is not String evse || !EVSEs.Contains(evse))
                return No("BadStartRequest");

            // The signatures last.
            if (!SignedByIssuerAndKey(ticket, out var ticketKey, out var ticketAlgorithm))
                return No(ticketKey is null ? "UnknownIssuer" : "BadSignature");

            if (request.Signatures.Count != 1 || !SharedTicket.Verifies(ticketKey!, request, request.Signatures[0], ticketAlgorithm!.Value))
                return No("BadSignature");

            started[id]    = requestBytes;
            LimitsKWh[id]  = decoded.MaxKWh is Decimal kWh && OperatorMaxKWh is Decimal most ? Math.Min(kWh, most) : decoded.MaxKWh ?? OperatorMaxKWh;

            return new StationAnswer(true);

        }

        private StationAnswer CheckStop(String                    Id,
                                        COSESign                  Ticket,
                                        Byte[]                    TicketBytes,
                                        SharedTicket              Decoded,
                                        COSESign                  Request,
                                        Func<String, CBORValue?>  Field)
        {

            if (!started.TryGetValue(Id, out var start))
                return new StationAnswer(false, "BadStartRequest", Kind: StationTransfer.Stop);

            if (Field("typ")?.AsText() != "StopRequest" || Field("v")?.AsInt64() != 2 ||
                Field("ticket")?.TryGetBytes(out var digest) != true || !digest.AsSpan().SequenceEqual(SHA256.HashData(TicketBytes)) ||
                Field("start")?. TryGetBytes(out var startDigest) != true || !startDigest.AsSpan().SequenceEqual(SHA256.HashData(start)))
                return new StationAnswer(false, "BadStartRequest", Kind: StationTransfer.Stop);

            if (!SignedByIssuerAndKey(Ticket, out var ticketKey, out var ticketAlgorithm) ||
                Request.Signatures.Count != 1 || !SharedTicket.Verifies(ticketKey!, Request, Request.Signatures[0], ticketAlgorithm!.Value))
                return new StationAnswer(false, "BadSignature", Kind: StationTransfer.Stop);

            if (ended.Contains(Id) || stopped.Contains(Id))
                return new StationAnswer(false, StationAnswer.NotCharging, Kind: StationTransfer.Stop);

            stopped.Add(Id);

            return new StationAnswer(true, Kind: StationTransfer.Stop);

        }

        /// <summary>
        /// Whether the ticket is signed by one of the issuers held and by its
        /// own key - and that key, where it was read.
        /// </summary>
        private Boolean SignedByIssuerAndKey(COSESign                     Ticket,
                                             out AsymmetricKeyParameter?  TicketKey,
                                             out COSEAlgorithm?           TicketAlgorithm)
        {

            TicketKey        = null;
            TicketAlgorithm  = null;

            var payload = CBORValue.Parse(Ticket.Payload!);

            if (!payload.TryGetValue(CBORValue.FromText("key"), out var key) ||
                !TestEMSP.TryKeyOf(key, out TicketAlgorithm, out TicketKey, out _))
                return false;

            var own     = Ticket.Signatures.FirstOrDefault(signature => SharedTicket.KeyIdOf(signature)?.SequenceEqual(SharedTicket.TicketKeyId) == true);

            if (own is null || !SharedTicket.Verifies(TicketKey, Ticket, own, TicketAlgorithm.Value))
                return false;

            var byIssuer = Ticket.Signatures.Any(signature => issuers.Any(issuer => SharedTicket.KeyIdOf(signature)?.SequenceEqual(issuer.KeyId) == true &&
                                                                                    SharedTicket.Verifies(issuer.Key, Ticket, signature, issuer.Algorithm)));

            if (!byIssuer)
                TicketKey = null;

            return byIssuer;

        }

        #endregion

    }

}
