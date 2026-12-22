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
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Org.BouncyCastle.Crypto;

using COSEAlgorithm     = org.GraphDefined.Vanaheimr.Illias.COSEAlgorithm;
using COSESign          = org.GraphDefined.Vanaheimr.Illias.COSESign;
using BCX509Certificate = Org.BouncyCastle.X509.X509Certificate;
using SharedTicket      = cloud.charging.open.protocols.WWCP.ChargingTickets.ChargingTicket;
using TicketStatusList  = cloud.charging.open.protocols.WWCP.ChargingTickets.TicketStatusList;

using cloud.charging.open.Smartphone.Charging;
using cloud.charging.open.Smartphone.Map;
using cloud.charging.open.Smartphone.Provider;

#endregion

namespace cloud.charging.open.Smartphone
{

    /// <summary>
    /// What came of showing a ticket to a station: the ticket, as it is kept
    /// now, the station's challenge, and its answer - null, where it gave
    /// none, and then the meter's signed value or the bill tells - and the
    /// charging session it started or stopped, where it did.
    /// </summary>
    /// <param name="Ticket">The ticket shown, with the request it was shown with.</param>
    /// <param name="Challenge">The station's challenge the request named.</param>
    /// <param name="Answer">The station's answer, or null.</param>
    /// <param name="Session">The charging session, where the station started or stopped one.</param>
    public sealed record StationResult(IssuedTicket      Ticket,
                                       StationChallenge  Challenge,
                                       StationAnswer?    Answer,
                                       ChargingSession?  Session  = null);


    public partial class Smartphone
    {

        #region Data

        /// <summary>
        /// Who a session started at the station was started by, and stopped by:
        /// the driver, there - no page of this phone.
        /// </summary>
        public const String AtTheStation = "the driver, at the station";

        /// <summary>
        /// One thing at a time with the tickets kept for a station offline:
        /// none is fetched twice, nor shown twice.
        /// </summary>
        private readonly SemaphoreSlim  offlineLock  = new (1, 1);

        private          TicketStatusList?  ticketStatus;

        private          OperatorRoots?     operatorRoots;
        private          Boolean            operatorRootsLoaded;
        private readonly Lock               operatorRootsLock  = new ();

        #endregion

        #region Properties

        /// <summary>
        /// The newest status list of the provider's tickets this phone checked,
        /// or null.
        /// </summary>
        public TicketStatusList? TicketStatus
            => ticketStatus;

        /// <summary>
        /// The roots of the CPOs the provider knows, as it gave them the last
        /// time this phone asked - kept, for a station offline -, or null.
        /// </summary>
        public OperatorRoots? OperatorRoots
        {
            get
            {
                lock (operatorRootsLock)
                {

                    if (!operatorRootsLoaded)
                    {
                        operatorRoots        = LoadOperatorRoots();
                        operatorRootsLoaded  = true;
                    }

                    return operatorRoots;

                }
            }
        }

        private String OperatorRootsFile
            => Path.Combine(ProviderPath, "operators.json");

        #endregion


        #region OfflineTickets()

        /// <summary>
        /// The tickets this phone keeps for a station offline: not shown to
        /// any station yet, and not over - the one that ends first first, and
        /// of those that end alike the one of the lowest id: the next shown.
        /// </summary>
        public IReadOnlyList<IssuedTicket> OfflineTickets()
        {

            var now = TimeProvider.GetUtcNow();

            return [ .. KeptTickets().Where  (ticket => ticket.Offline && !ticket.IsUsed && ticket.NotAfter > now).
                                      OrderBy(ticket => ticket.NotAfter).
                                      ThenBy (ticket => ticket.Id, StringComparer.Ordinal) ];

        }

        #endregion

        #region KeepOfflineTicketsAsync(CancellationToken = default)

        /// <summary>
        /// Keep as many tickets for a station offline as the provider's
        /// offline profile says (Charging Tickets 0.4, §5): each of its limits,
        /// good for its days from the start of this day in UTC - the same for
        /// every app -, with the conditions the provider requires of the
        /// account. Those taken back, as the provider's status list says, and
        /// those over are deleted first, with their keys. Where the provider
        /// holds the account to a number of open tickets, one is left free for
        /// a start through the provider.
        /// </summary>
        public async Task<(IReadOnlyList<IssuedTicket> Kept, String? Error)> KeepOfflineTicketsAsync(CancellationToken CancellationToken = default)
        {

            await offlineLock.WaitAsync(CancellationToken);

            try
            {

                var (standing, notAsked) = await StandingAtProviderAsync(CancellationToken);

                if (provider is not ProviderAccount account)
                    return ([], "This phone has no account at an e-mobility provider.");

                if (standing is null)
                    return (OfflineTickets(), notAsked);

                var what = $"{account.Party} issues no tickets for a station offline";

                if (standing.WhyNotActive is String notActive)
                    return (OfflineTickets(), $"{what}: {notActive}");

                if (!account.IsCertified)
                    return (OfflineTickets(), $"{account.Party} let the account in, and certified no account key of this phone: {notAsked}");

                if (standing.Offline is not OfflineProfile profile)
                    return (OfflineTickets(), $"{what}: it names no offline profile.");

                if (standing.KeyAlgorithm is not COSEAlgorithm algorithm)
                    return (OfflineTickets(), $"{what}: {standing.WhyNoKey}");

                if (standing.Conditions.WhyNotWritable is String unwritable)
                    return (OfflineTickets(), $"{what}: {unwritable}.");

                var (_, noStatus) = await TicketStatusOfAsync(account, CancellationToken);

                if (noStatus is not null)
                    Log.Warning(noStatus, "provider", "offline");

                DeleteTicketsOver();

                var kept  = OfflineTickets().ToList();
                var keep  = (Int32) profile.Keep;

                if (standing.Limits.MaxOpenTickets is UInt32 open && open > 1 && open <= keep)
                    keep = (Int32) open - 1;

                var now   = TimeProvider.GetUtcNow();

                while (kept.Count < keep)
                {

                    var (ticket, error) = await IssueAsync(account,
                                                           standing,
                                                           algorithm,
                                                           "",
                                                           profile.Limits,
                                                           standing.Conditions,
                                                           OfflineProfile.NotBefore(now),
                                                           profile.NotAfter(now),
                                                           Offline: true,
                                                           CancellationToken: CancellationToken);

                    if (ticket is null)
                        return (kept, error);

                    kept.Add(ticket);

                }

                return (kept, null);

            }
            finally
            {
                offlineLock.Release();
            }

        }

        #endregion

        #region TicketStatusFromProviderAsync(CancellationToken = default)

        /// <summary>
        /// The provider's status list of its tickets (Charging Tickets 0.4,
        /// §10.3), signed by one of the ticket issuers it names: a ticket this
        /// phone keeps that is on it was taken back - on another device of the
        /// account, say -, and is deleted with its key.
        /// </summary>
        public async Task<(TicketStatusList? Status, String? Error)> TicketStatusFromProviderAsync(CancellationToken CancellationToken = default)
        {

            await offlineLock.WaitAsync(CancellationToken);

            try
            {

                if (provider is not ProviderAccount account)
                    return (null, "This phone has no account at an e-mobility provider.");

                return await TicketStatusOfAsync(account, CancellationToken);

            }
            finally
            {
                offlineLock.Release();
            }

        }

        #endregion

        #region StartAtStationAsync(Station, EVSEId, OperatorRoots = null, CancellationToken = default)

        /// <summary>
        /// Start charging with a ticket shown to the station itself (Charging
        /// Tickets 0.4, §10.5 to §10.7): the phone's nonce answered with the
        /// station's signed challenge - which has to name the EVSE -, then a
        /// start request of version 2 naming that challenge, signed by the
        /// ticket's key alone, sent with the ticket. The ticket is kept as
        /// shown before it goes: it is shown once, whatever comes of it.
        /// </summary>
        /// <param name="Station">The station, over NFC or BLE.</param>
        /// <param name="EVSEId">The EVSE the driver picked.</param>
        /// <param name="OperatorRoots">The roots of the station's operator to prove it by - by default those of its CPO the provider gave (<see cref="OperatorRoots"/>); none, where it holds none: then it checks the challenge afterwards.</param>
        /// <param name="CancellationToken">To stop.</param>
        public async Task<(StationResult? Result, String? Error)> StartAtStationAsync(ITicketStation                          Station,
                                                                                      String                                  EVSEId,
                                                                                      IReadOnlyCollection<BCX509Certificate>? OperatorRoots      = null,
                                                                                      CancellationToken                       CancellationToken  = default)
        {

            await offlineLock.WaitAsync(CancellationToken);

            try
            {

                var now     = TimeProvider.GetUtcNow();
                var kept    = OfflineTickets();
                var ticket  = kept.Where         (ticket => ticket.NotBefore <= now).
                                   FirstOrDefault(ticket => WhyNotAt(ticket, EVSEId) is null);

                if (ticket is null)
                    return (null, kept.Count == 0
                                      ? "This phone keeps no ticket for a station offline: it fetches them while it is online."
                                      : $"None of the tickets this phone keeps is good at {EVSEId} now.");

                var nonce = RandomNumberGenerator.GetBytes(StationChallenge.Length);

                var (challenge, notProven) = await ChallengeOfAsync(Station, nonce, EVSEId, OperatorRoots, now, CancellationToken);

                if (challenge is null)
                    return (null, notProven);

                var request = StartRequests.Sign(StartRequests.StartPayloadAtStation(ticket.Ticket,
                                                                                     EVSEId,
                                                                                     now,
                                                                                     RandomNumberGenerator.GetBytes(16),
                                                                                     challenge.Challenge),
                                                 StartRequests.StartContentType,
                                                 ticket.TicketKey());

                // Kept as shown before it goes: a ticket shown is not shown again,
                // whether the station started on it or not.
                var shown = ticket with { EVSEId = EVSEId, Start = request, Challenge = challenge.Signed };

                if (!TryWriteOwnerOnly(TicketFile(ticket.Id), shown.ToStorageJSON(), out var notKept))
                    return (null, $"The charging ticket {ticket.Id} could not be kept as shown, and was not shown: {notKept}");

                var (answer, noAnswer) = await AnswerOfAsync(Station, StationTransfer.Start, StationTransfer.Map(ticket.Ticket, StationTransfer.Start, request), CancellationToken);

                var result = new StationResult(shown, challenge, answer);

                if (answer is null)
                {
                    Log.Warning($"The charging ticket {ticket.Id} was shown to the station {challenge.Station} for {EVSEId}, which gave no answer: {noAnswer}", "provider", "charging", "offline");
                    return (result, $"The station gave no answer: {noAnswer} Whether it started, its meter's signed start value tells - or the bill.");
                }

                if (!answer.Started)
                {
                    Log.Warning($"The station {challenge.Station} did not start at {EVSEId} on the charging ticket {ticket.Id}: {answer.Reason}{(answer.Text is not null ? $" ({answer.Text})" : "")}. The ticket is not shown again.",
                                "provider", "charging", "offline");
                    return (result, null);
                }

                var (session, notKeptAsSession) = KeepSessionAtStation(shown, challenge, EVSEId, request);

                Log.Notice($"The station {challenge.Station} started at {EVSEId} on the charging ticket {ticket.Id}{(challenge.Proven ? "" : challenge.Certified ? ", a station not proven yet: its challenge is checked once its operator's root is known" : ", a station whose key has no certificate yet: not proven, and its challenge's signature is checked once its key is known")}" +
                           (session is not null
                                ? $". The session is {session.Id}{(session.AtStation!.PriceKnown ? "" : ": the map does not know the station, and what it costs its bill says")}."
                                : $", and this phone could not keep the session: {notKeptAsSession}"),
                           "provider", "charging", "offline");

                return (result with { Session = session }, null);

            }
            finally
            {
                offlineLock.Release();
            }

        }

        #endregion

        #region StopAtStationAsync(Station, TicketId, OperatorRoots = null, CancellationToken = default)

        /// <summary>
        /// Stop a charge started on a ticket shown to the station: a new
        /// challenge of the station, which has to name the EVSE of the start,
        /// and a stop request of version 2 naming it and the start request as
        /// it was sent, signed by the ticket's key alone (Charging Tickets 0.4,
        /// §10.6). The station answers { "stopped" }; a charge that was over
        /// already it answers "NotCharging", which is stopped all the same.
        /// </summary>
        /// <param name="Station">The station, over NFC or BLE.</param>
        /// <param name="TicketId">The ticket the charge was started on.</param>
        /// <param name="OperatorRoots">The roots of the station's operator to prove it by - by default those of its CPO the provider gave.</param>
        /// <param name="CancellationToken">To stop.</param>
        public async Task<(StationResult? Result, String? Error)> StopAtStationAsync(ITicketStation                          Station,
                                                                                     String                                  TicketId,
                                                                                     IReadOnlyCollection<BCX509Certificate>? OperatorRoots      = null,
                                                                                     CancellationToken                       CancellationToken  = default)
        {

            await offlineLock.WaitAsync(CancellationToken);

            try
            {

                if (!TryReadTicket(TicketId, out var ticket, out var unreadable))
                    return (null, unreadable);

                if (!ticket.Offline || ticket.Start is null)
                    return (null, $"The charging ticket {TicketId} was not shown to a station.");

                if (ticket.Stop is not null)
                    return (null, $"The charge on the charging ticket {TicketId} was stopped already.");

                var now   = TimeProvider.GetUtcNow();
                var nonce = RandomNumberGenerator.GetBytes(StationChallenge.Length);

                var (challenge, notProven) = await ChallengeOfAsync(Station, nonce, ticket.EVSEId, OperatorRoots, now, CancellationToken);

                if (challenge is null)
                    return (null, notProven);

                var request = StartRequests.Sign(StartRequests.StopPayloadAtStation(ticket.Ticket,
                                                                                    ticket.Start,
                                                                                    now,
                                                                                    RandomNumberGenerator.GetBytes(16),
                                                                                    challenge.Challenge),
                                                 StartRequests.StopContentType,
                                                 ticket.TicketKey());

                var stopping = ticket with { Stop = request };

                if (!TryWriteOwnerOnly(TicketFile(ticket.Id), stopping.ToStorageJSON(), out var notKept))
                    return (null, $"The stop of the charge on the charging ticket {ticket.Id} could not be kept, and was not sent: {notKept}");

                var (answer, noAnswer) = await AnswerOfAsync(Station, StationTransfer.Stop, StationTransfer.Map(ticket.Ticket, StationTransfer.Stop, request), CancellationToken);

                if (answer is null)
                    return (new StationResult(stopping, challenge, null), $"The station gave no answer: {noAnswer} Whether it stopped, its meter's signed end value tells.");

                Log.Info($"The station {challenge.Station} {(answer.Success ? "stopped" : answer.Stopped ? "had ended" : $"did not stop ({answer.Reason})")} the charge at {ticket.EVSEId} on the charging ticket {ticket.Id}.",
                         "provider", "charging", "offline");

                // Stopped, or over already: the session of the ticket is over -
                // its meter's signed end value says what it charged.
                var session = SessionAtStationOf(ticket.Id);

                if (answer.Stopped && session is not null && session.IsActiveAt(TimeProvider.GetUtcNow()))
                {
                    if (Sessions.TryStop(session.Id, AtTheStation, null, out var stopped, out var notStopped, out _, out _))
                        session = stopped;
                    else
                        Log.Warning($"The station {challenge.Station} stopped the session {session.Id}, and this phone could not say so: {notStopped}", "provider", "charging", "offline");
                }

                return (new StationResult(stopping, challenge, answer, session), null);

            }
            finally
            {
                offlineLock.Release();
            }

        }

        #endregion


        #region FollowStationAsync(Station, SessionId, OperatorRoots = null, CancellationToken = default)

        /// <summary>
        /// Follow what the station indicates of a session it started on a
        /// ticket, for as long as the phone is in reach - over BLE: its meter's
        /// signed values, each kept with the session and checked as one of a
        /// live link is, its identification ("ID") the ticket's id. Ended once
        /// the meter signed the end of the transaction. A wrong value before
        /// the end stops the session, and the charge at the station, while it
        /// is in reach. The station falling silent ends nothing: the driver
        /// walked away, and the station charges on.
        /// </summary>
        /// <param name="Station">The station, over BLE.</param>
        /// <param name="SessionId">The session it started.</param>
        /// <param name="OperatorRoots">The roots of the station's operator, for a stop - by default those of its CPO the provider gave.</param>
        /// <param name="CancellationToken">To stop following.</param>
        public async Task<(ChargingSession? Session, String? Error)> FollowStationAsync(ITicketStation                          Station,
                                                                                       String                                  SessionId,
                                                                                       IReadOnlyCollection<BCX509Certificate>? OperatorRoots      = null,
                                                                                       CancellationToken                       CancellationToken  = default)
        {

            if (Sessions.Get(SessionId) is not ChargingSession session || session.AtStation is not StationStart atStation || session.LiveLink is null)
                return (null, $"There is no charging session '{SessionId}' started at a station on this phone.");

            try
            {

                await foreach (var bytes in Station.MeterValuesAsync(CancellationToken))
                {

                    if (!StationMeterValue.TryParse(bytes, out var text, out var notAValue))
                    {
                        Log.Warning($"The station {atStation.Station} indicated something for the session {SessionId}: {notAValue}", "charging", "offline");
                        continue;
                    }

                    var receivedAt  = TimeProvider.GetUtcNow();
                    var followed    = CheckValues(SessionId, kept => kept.WithUpdate(receivedAt, "BLE", atStation.Station, "OCMF", [ text ]));

                    if (followed?.LiveLink?.Refused == true)
                    {

                        if (followed.Ticket is ChargingTicketReference ticket)
                        {

                            var (stopped, notStopped) = await StopAtStationAsync(Station, ticket.Id, OperatorRoots, CancellationToken);

                            if (stopped?.Answer?.Stopped != true)
                                Log.Warning($"This phone stopped the session {SessionId} for a wrong signed value, and the station {atStation.Station} did not stop its charge: {notStopped ?? stopped?.Answer?.InWords}", "charging", "offline");

                        }

                        return (Sessions.Get(SessionId) ?? followed, null);

                    }

                    if (followed?.LiveLink?.EndedAt is not null)
                    {

                        // An end value no proof kept covers: checked with one of now.
                        if (followed.LiveLink.End is { Holds: null } && followed.Evidence is not null)
                        {
                            await KeepLatestProofAsync(followed, "at the end", CancellationToken);
                            followed = CheckValues(SessionId) ?? followed;
                        }

                        LogEnded(followed);

                        return (followed, null);

                    }

                }

            }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException)
            {
                // Out of reach: the station charges on.
                Log.Info($"The station {atStation.Station} is out of reach of the session {SessionId}: {e.Message}", "charging", "offline");
            }

            return (Sessions.Get(SessionId), null);

        }

        #endregion


        #region (private) KeepSessionAtStation(Ticket, Challenge, EVSEId, Request)

        /// <summary>
        /// The charging session a station started on a ticket shown to it,
        /// kept: at its EVSE as the map knows it - with its price, and at a
        /// station of a roaming network with the evidence of its station, where
        /// its proof was checked and holds -, else by its id alone, its price
        /// unknown. Its signed values come from the station (a live link of
        /// none, its payment reference the ticket's id).
        /// </summary>
        private (ChargingSession? Session, String? Error) KeepSessionAtStation(IssuedTicket      Ticket,
                                                                               StationChallenge  Challenge,
                                                                               String            EVSEId,
                                                                               Byte[]            Request)
        {

            var now                 = TimeProvider.GetUtcNow();
            var (location, evse)    = OnTheMap(EVSEId);
            ChargingTariff?   tariff    = null;
            SessionEvidence?  evidence  = null;

            if (location is not null && evse is not null)
            {

                if (RoamingNetwork.TrustAnchor is null)
                    tariff = location.Tariff;

                else
                {

                    var (station, checkedTariff, _) = CheckedStationOf(location, evse, RoamingNetwork, now);

                    if (station is not null && checkedTariff is not null)
                    {
                        tariff    = checkedTariff;
                        evidence  = EvidenceOf(station, evse);
                    }

                }

            }

            var atStation  = new StationStart(Challenge.Station,
                                              Convert.ToHexString(SHA256.HashData(Request)).ToLowerInvariant(),
                                              Challenge.Proven,
                                              tariff is not null,
                                              Challenge.Certified);

            var follow     = new LiveLinkFollow(new JObject(new JProperty("station",  Challenge.Station),
                                                            new JProperty("evse",     EVSEId),
                                                            new JProperty("ticket",   Ticket.Id.ToLowerInvariant())),
                                                null,
                                                now,
                                                PaymentReference: Ticket.Id.ToLowerInvariant());

            ChargingSession New(String Id, DateTimeOffset At)

                => location is not null && evse is not null && tariff is not null
                       ? ChargingSession.New(Id, location with { Tariff = tariff }, evse, At, AtTheStation, Ticket.Reference, null, evidence, follow with { HandedOverAt = At }) with { AtStation = atStation }
                       : new ChargingSession(Id,
                                             location?.Id       ?? Challenge.Station,
                                             location?.Name     ?? $"Station {Challenge.Station}",
                                             location?.Address  ?? "",
                                             location?.City     ?? "",
                                             location?.Operator ?? "",
                                             evse?.Uid          ?? EVSEId,
                                             evse?.EVSEId       ?? EVSEId,
                                             evse?.Standard     ?? "",
                                             evse?.PowerType    ?? "",
                                             evse?.MaxPowerKW   ?? 0m,
                                             0m,
                                             "",
                                             ChargingSession.DefaultTargetEnergyKWh,
                                             At,
                                             AtTheStation,
                                             Ticket:     Ticket.Reference,
                                             LiveLink:   follow with { HandedOverAt = At },
                                             AtStation:  atStation);

            return Sessions.TryStartAtStation(New, out var session, out var error)
                       ? (session, null)
                       : (null,    error);

        }

        #endregion

        #region (private) OnTheMap(EVSEId) / SessionAtStationOf(TicketId)

        /// <summary>
        /// The location and the EVSE of the map of the given EVSE id - the ids
        /// compared without their separators and case -, or nulls.
        /// </summary>
        private (ChargingLocation? Location, ChargingEVSE? EVSE) OnTheMap(String EVSEId)
        {

            var locations = RoamingNetwork.TrustAnchor is null
                                ? DemoLocations.All
                                : roamingLocations?.Locations ?? [];

            foreach (var location in locations)
                foreach (var evse in location.EVSEs)
                    if (EvenId(evse.EVSEId) == EvenId(EVSEId))
                        return (location, evse);

            return (null, null);

        }

        /// <summary>
        /// The session a station started on the given ticket, or null.
        /// </summary>
        private ChargingSession? SessionAtStationOf(String TicketId)

            => Sessions.All().FirstOrDefault(session => session.AtStation is not null &&
                                                        String.Equals(session.Ticket?.Id, TicketId, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// An EVSE id without its separators, in upper case: "DE*GEF*E2*1" and
        /// "DEGEFE21" are one.
        /// </summary>
        private static String EvenId(String Id)
            => new (Id.Where(character => character is not ('*' or '-' or ' ')).Select(Char.ToUpperInvariant).ToArray());

        #endregion


        #region (private) ChallengeOfAsync(Station, Nonce, EVSEId, OperatorRoots, Now, CancellationToken)

        /// <summary>
        /// The station's challenge to the given nonce, read, and naming the
        /// given EVSE - proven by the given roots, or by those of the EVSE's
        /// CPO this phone holds, where it holds any -, or why not.
        /// </summary>
        private async Task<(StationChallenge? Challenge, String? Error)> ChallengeOfAsync(ITicketStation                          Station,
                                                                                                 Byte[]                                  Nonce,
                                                                                                 String                                  EVSEId,
                                                                                                 IReadOnlyCollection<BCX509Certificate>? OperatorRoots,
                                                                                                 DateTimeOffset                          Now,
                                                                                                 CancellationToken                       CancellationToken)
        {

            Byte[] signed;

            try
            {
                signed = await Station.ChallengeAsync(Nonce, CancellationToken);
            }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException)
            {
                return (null, $"The station gave no challenge: {e.Message}");
            }

            // The roots of the CPO of the EVSE, as the provider gave them: a
            // station that leads to none of them is none of that CPO's. Where
            // this phone holds none of the CPO, the station is not proven, and
            // its challenge is checked afterwards (Charging Tickets 0.4, §13).
            var roots = OperatorRoots ?? this.OperatorRoots?.For(EVSEId, Now) ?? [];

            if (!StationChallenge.TryRead(signed, Nonce, roots, Now, out var challenge, out var bad))
                return (null, bad);

            if (!challenge.Names(EVSEId))
                return (null, $"The station {challenge.Station} names {String.Join(", ", challenge.EVSEs)} as its EVSEs, and not {EVSEId}: the ticket is not shown to it.");

            return (challenge, null);

        }

        #endregion

        #region (private) AnswerOfAsync(Station, Map, CancellationToken)

        private static async Task<(StationAnswer? Answer, String? Error)> AnswerOfAsync(ITicketStation     Station,
                                                                                        String             Kind,
                                                                                        Byte[]             Map,
                                                                                        CancellationToken  CancellationToken)
        {

            try
            {

                var bytes = await Station.SendAsync(Map, CancellationToken);

                return StationAnswer.TryParse(bytes, Kind, out var answer, out var unreadable)
                           ? (answer, null)
                           : (null,   unreadable);

            }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or OperationCanceledException)
            {
                return (null, e.Message);
            }

        }

        #endregion

        #region (private) WhyNotAt(Ticket, EVSEId)

        /// <summary>
        /// Why the given ticket is no good at the given EVSE, as far as its id
        /// tells: of the CPOs and EVSEs its conditions name. Its current and
        /// the country of its location the station checks.
        /// </summary>
        private static String? WhyNotAt(IssuedTicket  Ticket,
                                        String        EVSEId)
        {

            if (!COSESign.TryParse(Ticket.Ticket, out var message, out _) || message.Payload is null ||
                !SharedTicket.TryDecode(message.Payload, out var decoded, out var error))
                return $"The charging ticket {Ticket.Id} could not be read.";

            var conditions = decoded.Conditions;

            if (conditions?.EVSEs is IEnumerable<String> evses && !evses.Any(evse => EvenId(evse) == EvenId(EVSEId)))
                return $"The charging ticket {Ticket.Id} charges at {String.Join(", ", evses)} alone.";

            if (conditions?.CPOs is IEnumerable<String> cpos &&
                !cpos.Any(cpo => EvenId(EVSEId).StartsWith(EvenId(cpo), StringComparison.Ordinal)))
                return $"The charging ticket {Ticket.Id} charges with {String.Join(", ", cpos)} alone.";

            return null;

        }

        #endregion

        #region (private) TicketStatusOfAsync(Account, CancellationToken)

        private async Task<(TicketStatusList? Status, String? Error)> TicketStatusOfAsync(ProviderAccount    Account,
                                                                                          CancellationToken  CancellationToken  = default)
        {

            // The roots of the provider's CPOs, read again with every status
            // list (Charging Tickets 0.4, §10.2) - and the challenges of the
            // stations not proven yet checked against them.
            await ReadOperatorRootsAsync(Account, CancellationToken);

            var client        = ClientOf(Account);
            var issuersAsked  = await client.TicketIssuersAsync(CancellationToken);

            if (!issuersAsked.Success || issuersAsked.JSON is not JObject issuersJSON)
                return (null, $"{Account.Party} did not say its ticket issuers: {issuersAsked.Problem}");

            if (issuersJSON.Value<String>("emsp") is String emsp && emsp != Account.Party)
                return (null, $"{Account.Party} named its ticket issuers as those of {emsp}.");

            var now      = TimeProvider.GetUtcNow();
            var issuers  = new List<(AsymmetricKeyParameter Key, COSEAlgorithm Algorithm, Byte[] KeyId)>();

            foreach (var issuer in issuersJSON["issuers"] as JArray ?? [])
            {

                if (issuer.Value<String>("pem") is not { Length: > 0 } pem)
                    continue;

                try
                {

                    using var certificate = X509Certificate2.CreateFromPem(pem);

                    // Believed until its notAfter, and not after.
                    if (certificate.NotAfter.ToUniversalTime() <= now.UtcDateTime)
                        continue;

                    if (SigningKey.TryPublicKeyOf(certificate, out var algorithm, out var key, out _))
                        issuers.Add((key, algorithm.Value, SHA256.HashData(certificate.RawData)));

                }
                catch (CryptographicException)
                {
                    // Not a certificate: no issuer.
                }

            }

            if (issuers.Count == 0)
                return (null, $"{Account.Party} named no ticket issuer this phone can check a status list by.");

            var statusAsked = await client.TicketStatusAsync(CancellationToken);

            if (!statusAsked.Success || statusAsked.Body is not { Length: > 0 } signed)
                return (null, $"{Account.Party} gave no status list of its tickets: {statusAsked.Problem}");

            if (!TicketStatusList.TryVerify(signed, issuers, out var list, out var notVerified))
                return (null, $"The status list of {Account.Party} does not hold: {notVerified}");

            if (list.EMSP != Account.Party)
                return (null, $"The status list {Account.Party} gave is of {list.EMSP}.");

            if (list.NotAfter <= now)
                return (null, $"The status list {Account.Party} gave was over at {list.NotAfter:o}.");

            if (ticketStatus is null || list.IssuedAt >= ticketStatus.IssuedAt)
                ticketStatus = list;

            foreach (var ticket in KeptTickets().Where(ticket => ticket.Party == Account.Party && !ticket.IsUsed && list.IsRevoked(Convert.FromHexString(ticket.Id))))
                DeleteTicket(ticket, $"it was taken back at {Account.Party}, as its status list of {list.IssuedAt:o} says");

            return (list, null);

        }

        #endregion

        #region (private) ReadOperatorRootsAsync(Account, CancellationToken)

        /// <summary>
        /// The roots of the CPOs the provider knows, read and kept - those that
        /// do not hold left out, and said why -, and the challenges of the
        /// stations this phone could not prove checked against them. Where the
        /// provider gives none, the roots read before are kept: each believed
        /// until its "notAfter".
        /// </summary>
        private async Task ReadOperatorRootsAsync(ProviderAccount    Account,
                                                  CancellationToken  CancellationToken  = default)
        {

            var asked = await ClientOf(Account).TicketOperatorsAsync(CancellationToken);

            if (!asked.Success || asked.JSON is not JObject json)
            {
                Log.Warning($"{Account.Party} did not say the roots of its CPOs: {asked.Problem}", "provider", "offline");
                return;
            }

            if (!Provider.OperatorRoots.TryParse(Account.Party, json, TimeProvider.GetUtcNow(), out var roots, out var skipped, out var error))
            {
                Log.Warning(error, "provider", "offline");
                return;
            }

            foreach (var why in skipped)
                Log.Warning($"A root of a CPO of {Account.Party} is left out: {why}", "provider", "offline");

            lock (operatorRootsLock)
            {
                operatorRoots        = roots;
                operatorRootsLoaded  = true;
            }

            if (!TryWriteOwnerOnly(OperatorRootsFile, roots.ToStorageJSON(), out var notKept))
                Log.Warning($"The roots of the CPOs of {Account.Party} could not be kept: {notKept}", "provider", "offline");

            CheckStationsAfterwards(roots);

        }

        #endregion

        #region (private) LoadOperatorRoots()

        /// <summary>
        /// The roots of the CPOs as this phone kept them, of the provider of its
        /// account - or null.
        /// </summary>
        private OperatorRoots? LoadOperatorRoots()
        {

            if (!File.Exists(OperatorRootsFile))
                return null;

            try
            {

                using var reader = new JsonTextReader(new StringReader(File.ReadAllText(OperatorRootsFile))) { DateParseHandling = DateParseHandling.None };

                return JObject.Load(reader) is JObject json &&
                       Provider.OperatorRoots.TryParseStorage(json) is OperatorRoots roots &&
                       roots.EMSP == provider?.Party
                           ? roots
                           : null;

            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warning($"The roots of the CPOs in '{OperatorRootsFile}' could not be read: {e.Message}", "provider", "offline");
                return null;
            }

        }

        #endregion

        #region (private) CheckStationsAfterwards(Roots)

        /// <summary>
        /// The challenges of the stations this phone could not prove when it
        /// read them, checked against the roots of their CPOs the provider gives
        /// now (Charging Tickets 0.4, §10.5 and §13), their certificates as they
        /// were when the challenge was read: a challenge whose chain leads to
        /// one of them is proven now; one that leads to none does not hold, and
        /// is told to the driver - the session says so, and the log. A station
        /// of a CPO the provider still gives no root of stays not proven; one
        /// whose key has no certificate holds no chain to check.
        /// </summary>
        private void CheckStationsAfterwards(OperatorRoots Roots)
        {

            var now = TimeProvider.GetUtcNow();

            foreach (var session in Sessions.All().Where(session => session.AtStation?.IsToBeChecked == true && session.Ticket is not null))
            {

                var roots = Roots.For(session.EVSEId, now);

                if (roots.Count == 0)
                    continue;

                if (!TryReadTicket(session.Ticket!.Id, out var ticket, out _) || ticket.Challenge is not Byte[] challenge)
                    continue;

                var holds = StationChallenge.TryProve(challenge, roots, session.StartedAt, out var doesNotHold);

                if (!Sessions.TryCheckStation(session.Id,
                                              atStation => holds
                                                               ? atStation with { Proven = true,  CheckedAt = now }
                                                               : atStation with { CheckedAt = now, DoesNotHold = doesNotHold },
                                              out _,
                                              out var notKept))
                {
                    Log.Warning($"The challenge of the station {session.AtStation!.Station} of the session {session.Id} was checked, and this phone could not keep what came of it: {notKept}", "provider", "charging", "offline");
                    continue;
                }

                if (holds)
                    Log.Notice($"The station {session.AtStation!.Station} of the session {session.Id} at {session.EVSEId} is proven now: its challenge leads to a root of its operator, as {Roots.EMSP} gives them.",
                               "provider", "charging", "offline");

                else
                    Log.Warning($"The challenge of the station {session.AtStation!.Station} of the session {session.Id} at {session.EVSEId} does not hold: {doesNotHold?.TrimEnd('.')}. The ticket {ticket.Id} may have gone to somebody else than the operator - it is to be told to {Roots.EMSP}.",
                                "provider", "charging", "offline");

            }

        }

        #endregion

        #region (private) KeptTickets() / DeleteTicket(Ticket, Why) / DeleteTicketsOver()

        /// <summary>
        /// Every ticket this phone keeps a file of, as it reads.
        /// </summary>
        private IEnumerable<IssuedTicket> KeptTickets()
        {

            if (!Directory.Exists(ProviderTicketsPath))
                yield break;

            foreach (var file in Directory.EnumerateFiles(ProviderTicketsPath, "*.json"))
            {

                IssuedTicket? ticket = null;

                try
                {
                    if (!IssuedTicket.TryParseStorage(JObject.Parse(File.ReadAllText(file)), out ticket, out var error))
                        Log.Warning(error, "provider");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    Log.Warning($"The charging ticket in '{file}' could not be read: {e.Message}", "provider");
                }

                if (ticket is not null)
                    yield return ticket;

            }

        }

        /// <summary>
        /// A ticket kept for a station offline and not shown, deleted with its
        /// key: it charges nowhere any more.
        /// </summary>
        private void DeleteTicket(IssuedTicket  Ticket,
                                  String        Why)
        {

            try
            {
                File.Delete(TicketFile(Ticket.Id));
                Log.Notice($"The charging ticket {Ticket.Id} is deleted with its key: {Why}.", "provider", "offline");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning($"The charging ticket {Ticket.Id} could not be deleted, though {Why}: {e.Message}", "provider", "offline");
            }

        }

        /// <summary>
        /// The tickets kept for a station offline that are over without having
        /// been shown, deleted with their keys.
        /// </summary>
        private void DeleteTicketsOver()
        {

            var now = TimeProvider.GetUtcNow();

            foreach (var ticket in KeptTickets().Where(ticket => ticket.Offline && !ticket.IsUsed && ticket.NotAfter <= now))
                DeleteTicket(ticket, $"it was over at {ticket.NotAfter:o}");

        }

        #endregion

        #region (private) OfflineJSON()

        /// <summary>
        /// The tickets kept for a station offline, as the provider's page shows
        /// them: the profile, how many are kept, and the status list checked.
        /// </summary>
        private JObject? OfflineJSON(ProviderStanding? Standing)
        {

            if (provider is null)
                return null;

            var status = ticketStatus;

            return new JObject(
                       new JProperty("profile",    Standing?.Offline?.ToJSON()),
                       new JProperty("kept",       OfflineTickets().Count),
                       new JProperty("operators",  OperatorRoots?.ToJSON(TimeProvider.GetUtcNow())),
                       new JProperty("status",     status is null
                                                     ? null
                                                     : new JObject(
                                                           new JProperty("issuedAt",  status.IssuedAt.ToString("o")),
                                                           new JProperty("notAfter",  status.NotAfter.ToString("o")),
                                                           new JProperty("revoked",   status.Revoked.Count)
                                                       ))
                   );

        }

        #endregion

    }

}
