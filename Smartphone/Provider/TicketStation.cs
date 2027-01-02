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

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.COSE;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

using BCX509Certificate = Org.BouncyCastle.X509.X509Certificate;

#endregion

namespace cloud.charging.open.Smartphone.Provider
{

    /// <summary>
    /// A station a ticket is shown to, over NFC or BLE (Charging Tickets 0.4,
    /// §10.7), as the phone talks to it: the phone's nonce answered with the
    /// station's signed challenge, and a map of a ticket and a request
    /// answered with whether it started. How the bytes travel - APDUs or GATT
    /// writes - is the transport's.
    /// </summary>
    public interface ITicketStation
    {

        /// <summary>
        /// The phone's nonce, 16 bytes, answered with the station's challenge:
        /// a COSE_Sign1 of its station key (§10.5).
        /// </summary>
        Task<Byte[]> ChallengeAsync(Byte[]             Nonce,
                                    CancellationToken  CancellationToken = default);

        /// <summary>
        /// The map of the ticket and a request, answered with the station's
        /// answer: { "started" } or { "started": false, "reason" }.
        /// </summary>
        Task<Byte[]> SendAsync(Byte[]             Map,
                               CancellationToken  CancellationToken = default);

        /// <summary>
        /// What the station indicates after its answer to a start, for as long
        /// as the phone is in reach: each its meter's signed value of the
        /// charge, { "meter": "OCMF|{payload}|{signature}" }
        /// (<see cref="StationMeterValue"/>). Over BLE, indications of the
        /// Result characteristic; over NFC none - the phone is taken away.
        /// </summary>
        IAsyncEnumerable<Byte[]> MeterValuesAsync(CancellationToken CancellationToken = default)
            => AsyncEnumerable.Empty<Byte[]>();

    }


    /// <summary>
    /// The identifiers of a station that takes tickets (Charging Tickets 0.4,
    /// §10.7): the NFC application the phone emulates a card of, and the BLE
    /// service and characteristics of the station.
    /// </summary>
    public static class TicketStationIds
    {

        /// <summary>
        /// The AID of the NFC application: "OCCTKT" behind F0, a proprietary
        /// AID of category F (ISO/IEC 7816-5). Its version is not in it.
        /// </summary>
        public static readonly Byte[]  NFCApplication        = [ 0xF0, 0x4F, 0x43, 0x43, 0x54, 0x4B, 0x54 ];

        /// <summary>The GATT service of the station, its UUID alone in its advertisement.</summary>
        public static readonly Guid    BLEService            = Guid.Parse("b4d73cff-3858-4207-a70d-9f49affd77e7");

        /// <summary>The phone writes its nonce; the station indicates its challenge.</summary>
        public static readonly Guid    BLEChallenge          = Guid.Parse("5165c869-edcb-4879-ae43-b94a9820d716");

        /// <summary>The phone writes the map, in pieces.</summary>
        public static readonly Guid    BLERequest            = Guid.Parse("e9264bd6-2596-4c87-b02d-d013486b2f1d");

        /// <summary>The station indicates its answer, and meter values while it charges.</summary>
        public static readonly Guid    BLEResult             = Guid.Parse("e22ed1ab-d92d-4584-b4ba-199d47c5cc40");

    }


    /// <summary>
    /// The challenge of a station (Charging Tickets 0.4, §10.5): a COSE_Sign1
    /// of its station key, the key's certificate up to its operator's root in
    /// the protected "x5chain", over the phone's nonce and 16 random bytes of
    /// the station's - with the station's id, its EVSEs and its clock. A
    /// station whose key has no certificate yet signs without "x5chain",
    /// naming its key by its "kid", the SHA-256 of its SubjectPublicKeyInfo:
    /// not certified, and so not proven - its signature is checked afterwards,
    /// once its key is known.
    /// </summary>
    /// <param name="Station">The station, as it names itself.</param>
    /// <param name="EVSEs">Its EVSEs.</param>
    /// <param name="At">Its clock, as it signed.</param>
    /// <param name="Challenge">Its 16 random bytes: what a request to it names.</param>
    /// <param name="Proven">Whether its key's certificate leads to a root of an operator the phone holds: otherwise the phone checks it afterwards.</param>
    /// <param name="Signed">The COSE_Sign1 as it came: kept, to be checked afterwards where it was not proven.</param>
    /// <param name="KeyId">The "kid" of a station key without a certificate, the SHA-256 of its SubjectPublicKeyInfo - null where it came with its certificate.</param>
    public sealed record StationChallenge(String                 Station,
                                          IReadOnlyList<String>  EVSEs,
                                          DateTimeOffset         At,
                                          Byte[]                 Challenge,
                                          Boolean                Proven,
                                          Byte[]                 Signed,
                                          Byte[]?                KeyId  = null)
    {

        #region Data

        /// <summary>The length of the "kid" of a station key without a certificate: a SHA-256.</summary>
        public const Int32   KeyIdLength  = 32;

        /// <summary>What the payload of a challenge says it is.</summary>
        public const String  Type     = "StationChallenge";

        /// <summary>The version of the payload.</summary>
        public const Int32   Version  = 1;

        /// <summary>The length of the phone's nonce, and of the station's challenge.</summary>
        public const Int32   Length   = 16;

        #endregion

        #region Certified

        /// <summary>
        /// Whether it came with the certificate of its station key, and was
        /// signed by that key - else its signature is not checked yet.
        /// </summary>
        public Boolean Certified
            => KeyId is null;

        #endregion

        #region Names(EVSEId)

        /// <summary>
        /// Whether the station named the given EVSE among its own - as ids
        /// are compared: without their stars, dashes and spaces, in upper case.
        /// </summary>
        public Boolean Names(String EVSEId)

            => EVSEs.Any(evse => Even(evse) == Even(EVSEId));

        private static String Even(String Id)

            => new (Id.Where(character => character is not ('*' or '-' or ' ')).Select(Char.ToUpperInvariant).ToArray());

        #endregion

        #region (static) TryRead(Signed, Nonce, Roots, Now, out Challenge, out Error)

        /// <summary>
        /// The challenge a station answered the given nonce with: signed by
        /// the key of the first certificate of its chain, with that key's
        /// algorithm, and its payload naming that nonce. Proven, where the
        /// chain leads to one of the given roots of operators; not proven
        /// otherwise - the phone checks it afterwards, where it learns the
        /// operator's root. A chain that leads to none of the roots it was
        /// given is no challenge at all. Without a chain, of a station key that
        /// has no certificate yet and names itself by its "kid": not proven,
        /// whatever roots were given, and its signature not checked - the
        /// phone does not know the key -, its payload read all the same.
        /// </summary>
        /// <param name="Signed">The COSE_Sign1 as it came.</param>
        /// <param name="Nonce">The phone's nonce it answers.</param>
        /// <param name="Roots">The roots of operators the phone holds - none, where it holds none, e.g. offline.</param>
        /// <param name="Now">The phone's clock, to check the certificates at.</param>
        /// <param name="Challenge">The challenge.</param>
        /// <param name="Error">Why it is none.</param>
        public static Boolean TryRead(Byte[]                                     Signed,
                                      Byte[]                                     Nonce,
                                      IReadOnlyCollection<BCX509Certificate>     Roots,
                                      DateTimeOffset                             Now,
                                      [NotNullWhen(true)]  out StationChallenge? Challenge,
                                      [NotNullWhen(false)] out String?           Error)
        {

            Challenge = null;

            if (!COSESign1.TryParse(Signed, out var message, out var notCOSE) || message.Payload is null)
            {
                Error = $"The station's challenge is no COSE_Sign1 with its payload{(notCOSE is not null ? $": {notCOSE}" : ".")}";
                return false;
            }

            if (message.ProtectedHeader.Algorithm is not COSEAlgorithm algorithm)
            {
                Error = "The station's challenge names no algorithm in its protected header.";
                return false;
            }

            COSECertificateChain? chain;

            try
            {
                chain = message.ProtectedHeader.TryGet(COSEHeaderLabel.X5Chain, out _)
                            ? message.CertificateChain
                            : null;
            }
            catch (COSEException e)
            {
                Error = $"The station's challenge has no certificate chain: {e.Message}";
                return false;
            }

            Byte[]? keyId = null;

            if (chain is null)
            {

                // A station key without a certificate: named by its "kid"
                // alone, which this phone cannot check the signature with.
                if (message.KeyIdentifier is not { Length: KeyIdLength } kid)
                {
                    Error = "The station's challenge has neither a certificate chain in its protected header nor the \"kid\" of its key, the SHA-256 of its SubjectPublicKeyInfo: nothing names its key.";
                    return false;
                }

                keyId = kid;

            }

            else if (!message.Verify(chain.PublicKey(), out var badSignature, ExpectedAlgorithm: algorithm))
            {
                Error = $"The station's challenge is not signed by the key of its certificate: {badSignature}";
                return false;
            }

            var proven = false;

            if (chain is not null && Roots.Count > 0)
            {

                if (!message.VerifyWithCertificateChain(Roots, out _, out var unproven, ExpectedAlgorithm: algorithm, At: Now))
                {
                    Error = $"The station's key is not one of an operator this phone knows: {unproven}";
                    return false;
                }

                proven = true;

            }

            try
            {

                var payload = CBORValue.Parse(message.Payload);

                CBORValue Of(String Key)
                    => payload.TryGetValue(CBORValue.FromText(Key), out var value) ? value : throw new FormatException($"\"{Key}\" is missing.");

                if (Of("typ").AsText() != Type || Of("v").AsInt64() != Version)
                    throw new FormatException($"it says it is no \"{Type}\" of version {Version}.");

                if (!Of("nonce").AsBytes().AsSpan().SequenceEqual(Nonce))
                    throw new FormatException("it answers another nonce than this phone's.");

                var challenge = Of("challenge").AsBytes();

                if (challenge.Length != Length)
                    throw new FormatException($"its challenge is not {Length} bytes.");

                var evses = Of("evses").AsArray().Select(evse => evse.AsText()).ToArray();

                if (evses.Length == 0)
                    throw new FormatException("it names no EVSE.");

                Challenge  = new StationChallenge(Of("station").AsText(),
                                                  evses,
                                                  DateTimeOffset.FromUnixTimeSeconds(Of("at").AsInt64()),
                                                  challenge,
                                                  proven,
                                                  Signed,
                                                  keyId);
                Error      = null;
                return true;

            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or InvalidCastException or CBORException or ArgumentOutOfRangeException)
            {
                Error = $"The station's challenge is none: {e.Message}";
                return false;
            }

        }

        #endregion

        #region (static) TryProve(Signed, Roots, At, out Error)

        /// <summary>
        /// Whether the chain of a challenge kept leads to one of the given
        /// roots of its operator, its certificates good at the given time - the
        /// time it was read -, and the challenge was signed by the key of its
        /// first certificate (Charging Tickets 0.4, §10.5 and §13): checked
        /// afterwards, where the phone held no root of the station's operator
        /// when it read the challenge.
        /// </summary>
        /// <param name="Signed">The COSE_Sign1 as it came, and was kept.</param>
        /// <param name="Roots">The roots of the station's operator.</param>
        /// <param name="At">When the phone read the challenge.</param>
        /// <param name="Error">Why it does not hold.</param>
        public static Boolean TryProve(Byte[]                                  Signed,
                                       IReadOnlyCollection<BCX509Certificate>  Roots,
                                       DateTimeOffset                          At,
                                       [NotNullWhen(false)] out String?        Error)
        {

            if (!COSESign1.TryParse(Signed, out var message, out var notCOSE))
            {
                Error = $"The station's challenge is no COSE_Sign1{(notCOSE is not null ? $": {notCOSE}" : ".")}";
                return false;
            }

            if (message.ProtectedHeader.Algorithm is not COSEAlgorithm algorithm)
            {
                Error = "The station's challenge names no algorithm in its protected header.";
                return false;
            }

            if (!message.ProtectedHeader.TryGet(COSEHeaderLabel.X5Chain, out _))
            {
                Error = "The station's challenge has no certificate chain: its key is named by its \"kid\" alone.";
                return false;
            }

            try
            {

                if (!message.VerifyWithCertificateChain(Roots, out _, out var unproven, ExpectedAlgorithm: algorithm, At: At))
                {
                    Error = $"The station's key is not one of its operator's: {unproven}";
                    return false;
                }

            }
            catch (COSEException e)
            {
                Error = $"The station's challenge has no certificate chain: {e.Message}";
                return false;
            }

            Error = null;
            return true;

        }

        #endregion

    }


    /// <summary>
    /// What a station answers a ticket and a request with (Charging Tickets
    /// 0.4, §10.7): { "started": true } or { "started": false, "reason" } to a
    /// start, { "stopped": true } or { "stopped": false, "reason" } to a stop.
    /// Not signed: what the holder has afterwards is the meter's signed value.
    /// </summary>
    /// <param name="Success">Whether it started - or, to a stop, stopped.</param>
    /// <param name="Reason">Why not: one of <see cref="Reasons"/>, or as the station said it.</param>
    /// <param name="Text">What the station said beside "Unknown".</param>
    /// <param name="Kind">What it answers: <see cref="StationTransfer.Start"/> or <see cref="StationTransfer.Stop"/>.</param>
    public sealed record StationAnswer(Boolean  Success,
                                       String?  Reason  = null,
                                       String?  Text    = null,
                                       String   Kind    = StationTransfer.Start)
    {

        #region Reasons

        /// <summary>
        /// A stop of a charge that is over already: done, not refused.
        /// </summary>
        public const String NotCharging = "NotCharging";

        /// <summary>
        /// The reasons a station refuses with, and what each means to the
        /// driver.
        /// </summary>
        public static IReadOnlyDictionary<String, String> Reasons { get; } = new Dictionary<String, String> {
            [ "NoStatusList"    ] = "The station holds no list of the provider's tickets taken back that is still good: it takes no ticket of the provider until it is online again.",
            [ "UnknownIssuer"   ] = "The station does not know the provider's ticket issuer: its operator takes no ticket of this provider offline.",
            [ "BadSignature"    ] = "A signature of the ticket or the request does not hold.",
            [ "NotValidNow"     ] = "The ticket is not good now, by the station's clock.",
            [ "Revoked"         ] = "The ticket was taken back.",
            [ "AlreadyUsed"     ] = "The ticket was started on before: one ticket, one charge.",
            [ "NoLimits"        ] = "The ticket names no limit of energy or time, and a station offline starts none without.",
            [ "ConditionNotMet" ] = "The ticket's conditions do not hold at this EVSE.",
            [ "BadStartRequest" ] = "The request does not name this ticket, a charge on it, or one of the station's EVSEs.",
            [ "BadChallenge"    ] = "The request does not name the challenge the station just gave: ask again.",
            [ NotCharging       ] = "The charge on this ticket was over already.",
            [ "Unknown"         ] = "The station refused, and did not say why."
        };

        #endregion

        #region Properties

        /// <summary>
        /// Whether it answers a stop.
        /// </summary>
        public Boolean IsStop
            => Kind == StationTransfer.Stop;

        /// <summary>
        /// Whether it started on the ticket.
        /// </summary>
        public Boolean Started
            => !IsStop && Success;

        /// <summary>
        /// Whether the charge is stopped now: by this stop, or before it, as
        /// "NotCharging" says.
        /// </summary>
        public Boolean Stopped
            => IsStop && (Success || Reason == NotCharging);

        /// <summary>
        /// The key of its map that says whether: "started" or "stopped".
        /// </summary>
        public String Key
            => KeyOf(Kind);

        private static String KeyOf(String Kind)
            => Kind == StationTransfer.Stop ? "stopped" : "started";

        #endregion

        #region InWords

        /// <summary>
        /// What came of it, for the driver.
        /// </summary>
        public String InWords

            => Success
                   ? IsStop ? "Stopped." : "Started."
                   : Reason is String reason && Reasons.TryGetValue(reason, out var meaning)
                         ? reason == "Unknown" && Text is not null ? $"The station refused: {Text}" : meaning
                         : $"The station refused, for a reason this phone does not know: \"{Reason ?? Text}\".";

        #endregion

        #region (static) TryParse(Bytes, Kind, out Answer, out Error)

        /// <summary>
        /// The answer as the station sent it: a CBOR map { "started" } to a
        /// start, { "stopped" } to a stop, and, where it did not, its
        /// "reason" - a reason this phone does not know is kept as it came.
        /// </summary>
        /// <param name="Bytes">The answer as it came.</param>
        /// <param name="Kind">What it answers: <see cref="StationTransfer.Start"/> or <see cref="StationTransfer.Stop"/>.</param>
        public static Boolean TryParse(Byte[]                                  Bytes,
                                       String                                  Kind,
                                       [NotNullWhen(true)]  out StationAnswer? Answer,
                                       [NotNullWhen(false)] out String?        Error)
        {

            Answer = null;

            try
            {

                var map = CBORValue.Parse(Bytes);
                var key = KeyOf(Kind);

                if (!map.TryGetValue(CBORValue.FromText(key), out var said) || !said.TryGetBoolean(out var yes))
                    throw new FormatException($"it does not say whether it {key}.");

                String? Text(String Key)
                    => map.TryGetValue(CBORValue.FromText(Key), out var value) && value.TryGetText(out var text) ? text : null;

                Answer  = new StationAnswer(yes, yes ? null : Text("reason") ?? "Unknown", Text("text"), Kind);
                Error   = null;
                return true;

            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or InvalidCastException or CBORException)
            {
                Error = $"The station's answer is none: {e.Message}";
                return false;
            }

        }

        #endregion

        #region ToBytes()

        /// <summary>
        /// The answer as a station sends it.
        /// </summary>
        public Byte[] ToBytes()
        {

            var entries = new List<KeyValuePair<CBORValue, CBORValue>> {
                              new (CBORValue.FromText(Key), CBORValue.FromBoolean(Success))
                          };

            if (!Success)
                entries.Add(new (CBORValue.FromText("reason"), CBORValue.FromText(Reason ?? "Unknown")));

            if (!Success && Text is not null)
                entries.Add(new (CBORValue.FromText("text"),   CBORValue.FromText(Text)));

            return CBORValue.FromMap(entries).ToByteArray(CBORWriterOptions.Canonical);

        }

        #endregion

    }


    /// <summary>
    /// A signed value of the station's meter, as the station indicates it
    /// while it charges: one CBOR map { "meter": "OCMF|{payload}|{signature}" },
    /// the signed document as the meter wrote it - the same a live link
    /// brings, checked the same way. Its identification ("ID") is the ticket's
    /// id, the idToken the station started with (§10.8).
    /// </summary>
    public static class StationMeterValue
    {

        /// <summary>The key of the signed value in the map.</summary>
        public const String Key = "meter";

        /// <summary>
        /// The signed document of what the station indicated - or why it is
        /// none.
        /// </summary>
        public static Boolean TryParse(Byte[]                            Bytes,
                                       [NotNullWhen(true)]  out String?  Text,
                                       [NotNullWhen(false)] out String?  Error)
        {

            Text = null;

            try
            {

                if (!CBORValue.Parse(Bytes).TryGetValue(CBORValue.FromText(Key), out var value) || !value.TryGetText(out var text))
                    throw new FormatException($"it holds no \"{Key}\".");

                if (!text.StartsWith("OCMF|", StringComparison.Ordinal))
                    throw new FormatException("its signed value is no OCMF document.");

                Text   = text;
                Error  = null;
                return true;

            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or InvalidCastException or CBORException)
            {
                Error = $"What the station indicated is no meter value: {e.Message}";
                return false;
            }

        }

        /// <summary>
        /// A signed value as a station indicates it.
        /// </summary>
        public static Byte[] ToBytes(String Text)

            => CBORValue.FromMap([ new (CBORValue.FromText(Key), CBORValue.FromText(Text)) ]).ToByteArray(CBORWriterOptions.Canonical);

    }


    /// <summary>
    /// What a phone sends a station (Charging Tickets 0.4, §10.7): one CBOR
    /// map of the ticket and the request, each the bytes of its COSE_Sign -
    /// { "ticket", "start" } to start, { "ticket", "stop" } to stop.
    /// </summary>
    public static class StationTransfer
    {

        /// <summary>The key of a start request in the map.</summary>
        public const String  Start  = "start";

        /// <summary>The key of a stop request in the map.</summary>
        public const String  Stop   = "stop";

        /// <summary>
        /// The map of a ticket and a request.
        /// </summary>
        /// <param name="Ticket">The ticket, as the provider issued it.</param>
        /// <param name="Kind"><see cref="Start"/> or <see cref="Stop"/>.</param>
        /// <param name="Request">The request, signed by the ticket's key.</param>
        public static Byte[] Map(Byte[]  Ticket,
                                 String  Kind,
                                 Byte[]  Request)

            => CBORValue.FromMap([
                   new (CBORValue.FromText("ticket"),  CBORValue.FromBytes(Ticket)),
                   new (CBORValue.FromText(Kind),      CBORValue.FromBytes(Request))
               ]).ToByteArray(CBORWriterOptions.Canonical);

        /// <summary>
        /// The ticket and the request of a map, as a station reads it.
        /// </summary>
        public static Boolean TryRead(Byte[]                                  Map,
                                      [NotNullWhen(true)]  out Byte[]?        Ticket,
                                      [NotNullWhen(true)]  out String?        Kind,
                                      [NotNullWhen(true)]  out Byte[]?        Request)
        {

            Ticket   = null;
            Kind     = null;
            Request  = null;

            try
            {

                var map = CBORValue.Parse(Map);

                if (!map.TryGetValue(CBORValue.FromText("ticket"), out var ticket) || !ticket.TryGetBytes(out Ticket))
                    return false;

                foreach (var kind in new[] { Start, Stop })
                    if (map.TryGetValue(CBORValue.FromText(kind), out var request) && request.TryGetBytes(out Request))
                    {
                        Kind = kind;
                        return true;
                    }

                Ticket = null;
                return false;

            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or CBORException)
            {
                return false;
            }

        }

    }


    /// <summary>
    /// How a map goes over BLE (Charging Tickets 0.4, §10.7): in writes with
    /// response of the ATT MTU less three bytes each, the first beginning
    /// with the length of the map, four bytes, big-endian.
    /// </summary>
    public static class BLEFrames
    {

        /// <summary>The smallest ATT MTU there is: BLE 4.0.</summary>
        public const Int32 SmallestMTU  = 23;

        /// <summary>What a write takes of the MTU: its opcode and handle.</summary>
        public const Int32 WriteHeader  = 3;

        /// <summary>
        /// The pieces of a map, for the given MTU.
        /// </summary>
        public static IReadOnlyList<Byte[]> Split(Byte[]  Map,
                                                  Int32   MTU)
        {

            if (MTU < SmallestMTU)
                throw new ArgumentOutOfRangeException(nameof(MTU), $"An ATT MTU is {SmallestMTU} bytes at least.");

            var framed = new Byte[4 + Map.Length];
            BinaryPrimitives.WriteUInt32BigEndian(framed, (UInt32) Map.Length);
            Map.CopyTo(framed, 4);

            return framed.Chunk(MTU - WriteHeader).ToArray();

        }

        /// <summary>
        /// The map of the pieces as they came - or null, where they are not
        /// all there yet. More than the length says is no map.
        /// </summary>
        public static Byte[]? Join(IEnumerable<Byte[]> Pieces)
        {

            var received = Pieces.SelectMany(piece => piece).ToArray();

            if (received.Length < 4)
                return null;

            var length = BinaryPrimitives.ReadUInt32BigEndian(received);

            if (received.Length - 4 < length)
                return null;

            if (received.Length - 4 > length)
                throw new FormatException($"The pieces hold {received.Length - 4} bytes, and the map is {length}.");

            return received[4..];

        }

    }

}
