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

using System.Net;
using System.Security.Cryptography;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.Smartphone.Provider;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

#endregion

namespace cloud.charging.open.Smartphone.Tests
{

    /// <summary>
    /// Tickets kept for a station offline and shown to it (Charging Tickets
    /// 0.4, §5 and §10): as many as the provider's offline profile says, each
    /// of its limits and beginning at the start of the day in UTC; deleted
    /// with their keys where the provider's signed status list says they were
    /// taken back; shown once to a station that proved itself with a challenge
    /// naming the EVSE, with a start request of version 2 - and stopped with a
    /// stop request of version 2 naming that start.
    /// </summary>
    public partial class ProviderTests
    {

        #region (helpers)

        private static JObject AnOfflineProfile(Int32 Count = 3)

            => new (new JProperty("limits",        new JObject(new JProperty("maxKWh", 20))),
                    new JProperty("validityDays",  7),
                    new JProperty("count",         Count),
                    new JProperty("notBefore",     OfflineProfile.StartOfDayUTC));

        /// <summary>
        /// An account with tickets kept for a station offline, and a station
        /// that holds the provider's issuers and its status list.
        /// </summary>
        private async Task<(IReadOnlyList<IssuedTicket> Kept, TestStation Station)> WithOfflineTickets(Int32         Count    = 3,
                                                                                                       TestStation?  Station  = null)
        {

            await WithAnAccount();

            emsp!.Offline = AnOfflineProfile(Count);

            var (kept, error) = await smartphone!.KeepOfflineTicketsAsync();

            Assert.That(error,       Is.Null);
            Assert.That(kept.Count,  Is.EqualTo(Count));

            var station = Station ?? new TestStation();
            station.SetTicketIssuers(emsp.IssuerCertificates);

            Assert.That(station.SetTicketStatus(emsp.StatusList()), Is.True, "the station took no status list");

            return (kept, station);

        }

        #endregion


        #region TicketsAreKeptAsTheOfflineProfileSays()

        /// <summary>
        /// As many tickets as the offline profile says, each of its limits,
        /// beginning at the start of the day in UTC and good for its days - and
        /// asked for again, none more.
        /// </summary>
        [Test]
        public async Task TicketsAreKeptAsTheOfflineProfileSays()
        {

            var (_, driver) = await WithAnAccount();

            emsp!.Offline = AnOfflineProfile();

            var (kept, error) = await smartphone!.KeepOfflineTicketsAsync();
            var startOfDay    = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);

            Assert.That(error,       Is.Null);
            Assert.That(kept.Count,  Is.EqualTo(3));

            using (Assert.EnterMultipleScope())
            {
                foreach (var ticket in kept)
                {

                    var payload = PayloadOf(ticket.Ticket);

                    Assert.That(Of(payload, "v").  AsInt64(),                      Is.EqualTo(3));
                    Assert.That(Of(payload, "nbf").AsInt64(),                      Is.EqualTo(startOfDay.ToUnixTimeSeconds()),              "not the start of the day in UTC");
                    Assert.That(Of(payload, "exp").AsInt64(),                      Is.EqualTo(startOfDay.AddDays(7).ToUnixTimeSeconds()),   "not good for the days of the profile");
                    Assert.That(Of(Of(payload, "limits"), "kWh").AsInt64(),        Is.EqualTo(20));
                    Assert.That(KeptTicket(ticket.Id)["offline"]?.Value<Boolean>(), Is.True);
                    Assert.That(ticket.IsUsed,                                     Is.False);

                }
            }

            (kept, error) = await smartphone.KeepOfflineTicketsAsync();

            var (status, seen) = await Send(driver, HttpMethod.Get, "api/v1/provider");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(error,                                                     Is.Null);
                Assert.That(kept.Count,                                                Is.EqualTo(3));
                Assert.That(emsp.Tickets.Count,                                        Is.EqualTo(3), "tickets asked for that were kept already");
                Assert.That(status,                                                    Is.EqualTo(HttpStatusCode.OK));
                Assert.That(seen["offline"]?["kept"]?.Value<Int32>(),                  Is.EqualTo(3), seen.ToString());
                Assert.That(seen["offline"]?["profile"]?["validityDays"]?.Value<Int32>(), Is.EqualTo(7), seen.ToString());
                Assert.That(seen["offline"]?["status"]?["revoked"]?.Value<Int32>(),    Is.EqualTo(0), seen.ToString());
            }

        }

        #endregion

        #region NoTicketIsKeptWithoutAnOfflineProfile()

        /// <summary>
        /// A provider that names no offline profile gets asked for no ticket to
        /// keep.
        /// </summary>
        [Test]
        public async Task NoTicketIsKeptWithoutAnOfflineProfile()
        {

            await WithAnAccount();

            var (kept, error) = await smartphone!.KeepOfflineTicketsAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(error,               Does.Contain("offline profile"));
                Assert.That(kept,                Is.Empty);
                Assert.That(emsp!.Tickets,       Is.Empty);
            }

        }

        #endregion

        #region OneOpenTicketIsLeftForAStartThroughTheProvider()

        /// <summary>
        /// Where the provider holds the account to as many open tickets as the
        /// profile says, one fewer is kept: a start through the provider still
        /// gets one.
        /// </summary>
        [Test]
        public async Task OneOpenTicketIsLeftForAStartThroughTheProvider()
        {

            await WithAnAccount();

            emsp!.Offline = AnOfflineProfile();
            emsp.AccountLimits("phone1", new JObject(new JProperty("maxOpenTickets", 3)));

            var (kept, error) = await smartphone!.KeepOfflineTicketsAsync();

            Assert.That(error,       Is.Null);
            Assert.That(kept.Count,  Is.EqualTo(2));

            var (ticket, problem) = await smartphone.TicketForStartAsync("DE*GEF*E1*1");

            Assert.That(ticket, Is.Not.Null, problem);

        }

        #endregion

        #region ATicketTakenBackIsDeletedWithItsKey()

        /// <summary>
        /// A ticket the provider's status list says was taken back is deleted,
        /// with its key; the others are kept.
        /// </summary>
        [Test]
        public async Task ATicketTakenBackIsDeletedWithItsKey()
        {

            var (kept, _) = await WithOfflineTickets();

            emsp!.Revoke(kept[0].Id, "driver");

            var (list, error) = await smartphone!.TicketStatusFromProviderAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(error,                                   Is.Null);
                Assert.That(list?.Revoked.Count,                     Is.EqualTo(1));
                Assert.That(smartphone.OfflineTickets().Count,       Is.EqualTo(2));
                Assert.That(smartphone.OfflineTickets().Select(ticket => ticket.Id), Does.Not.Contain(kept[0].Id));
                Assert.That(File.Exists(Path.Combine(directory, Smartphone.ProviderDirectoryName, "tickets", kept[0].Id + ".json")), Is.False, "its key is still there");
            }

            // Kept again: one more in its place.
            var (again, _) = await smartphone.KeepOfflineTicketsAsync();

            Assert.That(again.Count, Is.EqualTo(3));

        }

        #endregion

        #region AStatusListThatDoesNotHoldDeletesNothing()

        /// <summary>
        /// A status list signed by a key that is no ticket issuer of the
        /// provider, or of another provider, deletes nothing.
        /// </summary>
        [TestCase("statusOfOtherIssuer", "not signed by a ticket issuer")]
        [TestCase("statusOfOtherEMSP",   "is of DE*XYZ")]
        public async Task AStatusListThatDoesNotHoldDeletesNothing(String Misbehave, String Said)
        {

            var (kept, _) = await WithOfflineTickets();

            emsp!.Revoke(kept[0].Id, "driver");
            emsp.Misbehave = Misbehave;

            var (list, error) = await smartphone!.TicketStatusFromProviderAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(list,                                Is.Null);
                Assert.That(error,                               Does.Contain(Said));
                Assert.That(smartphone.OfflineTickets().Count,   Is.EqualTo(3));
            }

        }

        #endregion


        #region AStationOfflineStartsOnATicketAndStops()

        /// <summary>
        /// A station that proves itself by a key its operator's root certifies,
        /// and names the EVSE: a start request of version 2 naming its
        /// challenge and the ticket, signed by the ticket's key - started on,
        /// the ticket's id its idToken; the ticket kept as shown, and not shown
        /// again. Stopped by a stop request of version 2 naming that start.
        /// </summary>
        [Test]
        public async Task AStationOfflineStartsOnATicketAndStops()
        {

            var (kept, station) = await WithOfflineTickets();

            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(result, Is.Not.Null, error);

            var shown    = result!.Ticket;
            var request  = PayloadOf(shown.Start!);

            using (Assert.EnterMultipleScope())
            {

                Assert.That(error,                                    Is.Null);
                Assert.That(result.Answer?.Started,                   Is.True, result.Answer?.InWords);
                Assert.That(result.Challenge.Proven,                  Is.True, "the station is not proven by its operator's root");
                Assert.That(result.Challenge.Station,                 Is.EqualTo(station.Id));
                Assert.That(shown.Id,                                 Is.EqualTo(kept.Min(ticket => ticket.Id)), "not the ticket next in line");
                Assert.That(station.IdTokens,                         Does.Contain(shown.Id));
                Assert.That(shown.Id,                                 Does.Match("^[0-9a-f]{32}$"));

                Assert.That(Of(request, "typ").AsText(),              Is.EqualTo("StartRequest"));
                Assert.That(Of(request, "v").AsInt64(),               Is.EqualTo(2));
                Assert.That(Of(request, "evse").AsText(),             Is.EqualTo("DE*GEF*E2*1"));
                Assert.That(Of(request, "challenge").AsBytes(),       Is.EqualTo(result.Challenge.Challenge));
                Assert.That(Of(request, "ticket").AsBytes(),          Is.EqualTo(SHA256.HashData(shown.Ticket)));

                Assert.That(KeptTicket(shown.Id)["start"],            Is.Not.Null, "not kept as shown");
                Assert.That(KeptTicket(shown.Id)["challenge"],        Is.Not.Null, "the station's challenge is not kept");
                Assert.That(smartphone.OfflineTickets().Count,        Is.EqualTo(2));
                Assert.That(smartphone.OfflineTickets().Select(ticket => ticket.Id), Does.Not.Contain(shown.Id));

            }

            var (stopped, notStopped) = await smartphone.StopAtStationAsync(station, shown.Id, [ station.Root ]);

            Assert.That(stopped, Is.Not.Null, notStopped);

            var stop = PayloadOf(stopped!.Ticket.Stop!);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(stopped.Answer?.Stopped,                  Is.True, stopped.Answer?.InWords);
                Assert.That(stopped.Answer?.Success,                  Is.True);
                Assert.That(station.Stopped,                          Does.Contain(shown.Id));
                Assert.That(Of(stop, "typ").AsText(),                 Is.EqualTo("StopRequest"));
                Assert.That(Of(stop, "v").AsInt64(),                  Is.EqualTo(2));
                Assert.That(Of(stop, "start").AsBytes(),              Is.EqualTo(SHA256.HashData(shown.Start!)), "the stop names another start");
                Assert.That(Of(stop, "challenge").AsBytes(),          Is.Not.EqualTo(result.Challenge.Challenge), "the stop names the start's challenge");
                Assert.That(KeptTicket(shown.Id)["stop"],             Is.Not.Null);
            }

            (_, notStopped) = await smartphone.StopAtStationAsync(station, shown.Id, [ station.Root ]);

            Assert.That(notStopped, Does.Contain("stopped already"));

        }

        #endregion

        #region AChargeOverAlreadyIsStoppedAllTheSame()

        /// <summary>
        /// A stop of a charge that ended by itself - unplugged, its limit
        /// reached - is answered "NotCharging": stopped, not refused.
        /// </summary>
        [Test]
        public async Task AChargeOverAlreadyIsStoppedAllTheSame()
        {

            var (_, station) = await WithOfflineTickets();

            var (started, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(started?.Answer?.Started, Is.True, error);

            station.End(started!.Ticket.Id);

            var (stopped, notStopped) = await smartphone.StopAtStationAsync(station, started.Ticket.Id, [ station.Root ]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(notStopped,                           Is.Null);
                Assert.That(stopped?.Answer?.Success,             Is.False);
                Assert.That(stopped?.Answer?.Reason,              Is.EqualTo(StationAnswer.NotCharging));
                Assert.That(stopped?.Answer?.Stopped,             Is.True, "a charge over already is not stopped");
                Assert.That(stopped?.Answer?.InWords,             Does.Contain("over already"));
                Assert.That(station.Stopped,                      Is.Empty);
            }

        }

        #endregion

        #region ATicketIsShownOnceWhateverCameOfIt()

        /// <summary>
        /// A station that refuses - here, as it holds no status list - says
        /// why; the ticket it was shown is not shown again, and the next start
        /// takes another.
        /// </summary>
        [Test]
        public async Task ATicketIsShownOnceWhateverCameOfIt()
        {

            var (kept, _) = await WithOfflineTickets();

            var station = new TestStation();
            station.SetTicketIssuers(emsp!.IssuerCertificates);

            var (refused, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(error,                                Is.Null);
                Assert.That(refused?.Answer?.Started,             Is.False);
                Assert.That(refused?.Answer?.Reason,              Is.EqualTo("NoStatusList"));
                Assert.That(refused?.Answer?.InWords,             Does.Contain("no list"));
                Assert.That(smartphone.OfflineTickets().Count,    Is.EqualTo(2));
            }

            Assert.That(station.SetTicketStatus(emsp.StatusList()), Is.True);

            var (started, _) = await smartphone.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(started?.Answer?.Started,             Is.True, started?.Answer?.InWords);
                Assert.That(started?.Ticket.Id,                   Is.Not.EqualTo(refused?.Ticket.Id));
                Assert.That(smartphone.OfflineTickets().Count,    Is.EqualTo(1));
            }

        }

        #endregion

        #region AStationWithoutTheOperatorsRootIsCheckedAfterwards()

        /// <summary>
        /// A phone that holds no root of operators shows the ticket all the
        /// same, and keeps the challenge to check it afterwards; a phone that
        /// holds roots and not the station's shows none.
        /// </summary>
        [Test]
        public async Task AStationWithoutTheOperatorsRootIsCheckedAfterwards()
        {

            var (_, station) = await WithOfflineTickets();

            var (notOfOurs, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ new TestStation().Root ]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(notOfOurs,                            Is.Null);
                Assert.That(error,                                Does.Contain("not one of an operator"));
                Assert.That(smartphone.OfflineTickets().Count,    Is.EqualTo(3), "a ticket was shown to a station of an operator this phone does not know");
            }

            var (unproven, problem) = await smartphone.StartAtStationAsync(station, "DE*GEF*E2*1");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(unproven?.Answer?.Started,            Is.True, problem);
                Assert.That(unproven?.Challenge.Proven,           Is.False);
                Assert.That(KeptTicket(unproven!.Ticket.Id)["challenge"], Is.Not.Null, "nothing kept to check afterwards");
            }

        }

        #endregion

        #region AStationWithoutACertificateIsNotProven()

        /// <summary>
        /// A station whose key has no certificate yet signs its challenge
        /// without "x5chain", naming its key by its "kid": it is shown the
        /// ticket all the same - not proven, whatever roots this phone holds,
        /// and its challenge's signature not checked -, its challenge kept with
        /// the ticket to be checked afterwards, and the session says so.
        /// </summary>
        [Test]
        public async Task AStationWithoutACertificateIsNotProven()
        {

            var (_, station) = await WithOfflineTickets();

            station.Certified = false;

            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(result?.Session, Is.Not.Null, error);

            var json = smartphone.SessionJSON(result!.Session!, DateTimeOffset.UtcNow);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Answer?.Started,                            Is.True);
                Assert.That(result.Challenge.Proven,                           Is.False, "proven by roots its key has no certificate of");
                Assert.That(result.Challenge.Certified,                        Is.False);
                Assert.That(result.Challenge.KeyId,                            Has.Length.EqualTo(StationChallenge.KeyIdLength));
                Assert.That(result.Session!.AtStation?.Certified,              Is.False);
                Assert.That(result.Session.AtStation?.Proven,                  Is.False);
                Assert.That(json["station"]?["certified"]?.Value<Boolean>(),   Is.False, json.ToString());
                Assert.That(KeptTicket(result.Ticket.Id)["challenge"],         Is.Not.Null, "nothing kept to check afterwards");
            }

            // Of another nonce, all the same: no challenge.
            station.Misbehave = "otherNonce";

            var (other, notOther) = await smartphone.StartAtStationAsync(station, "DE*GEF*E2*1");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(other,                                             Is.Null);
                Assert.That(notOther,                                          Does.Contain("another nonce"));
            }

        }

        #endregion

        #region NoTicketIsShownToAStationThatDoesNotProveItself()

        /// <summary>
        /// A station that does not name the EVSE, answers another nonce, signs
        /// with a key its certificate does not name, or names its key neither
        /// by a certificate nor by a "kid", is shown no ticket.
        /// </summary>
        [TestCase(null,          "DE*GEF*E9*1", "not DE*GEF*E2*1")]
        [TestCase("otherNonce",  null,          "another nonce")]
        [TestCase("unsigned",    null,          "not signed by the key of its certificate")]
        [TestCase("nameless",    null,          "nothing names its key")]
        public async Task NoTicketIsShownToAStationThatDoesNotProveItself(String? Misbehave, String? OtherEVSE, String Said)
        {

            var (_, station) = await WithOfflineTickets();

            station.Misbehave = Misbehave;

            if (OtherEVSE is not null)
                station.EVSEs = [ OtherEVSE ];

            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result,                               Is.Null);
                Assert.That(error,                                Does.Contain(Said));
                Assert.That(station.IdTokens,                     Is.Empty);
                Assert.That(smartphone.OfflineTickets().Count,    Is.EqualTo(3));
            }

        }

        #endregion

        #region AStationThatGivesNoAnswerKeepsTheTicketShown()

        /// <summary>
        /// A station that gives no answer - the phone taken away - leaves the
        /// ticket shown: whether it started, the meter's value tells.
        /// </summary>
        [Test]
        public async Task AStationThatGivesNoAnswerKeepsTheTicketShown()
        {

            var (_, station) = await WithOfflineTickets();

            station.Misbehave = "silent";

            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result?.Answer,                       Is.Null);
                Assert.That(error,                                Does.Contain("no answer"));
                Assert.That(smartphone.OfflineTickets().Count,    Is.EqualTo(2));
            }

        }

        #endregion

        #region AStationRefusesATicketTakenBackAndHoldsOthersToItsLimits()

        /// <summary>
        /// A ticket taken back after the phone last asked is refused by a
        /// station that holds the newer list; one that is not is started on,
        /// held to the lower limit of the station's operator.
        /// </summary>
        [Test]
        public async Task AStationRefusesATicketTakenBackAndHoldsOthersToItsLimits()
        {

            var (_, station) = await WithOfflineTickets();

            // The ticket the phone shows next.
            emsp!.Revoke(smartphone!.OfflineTickets()[0].Id, "operator");

            await Task.Delay(TimeSpan.FromSeconds(1.1));

            Assert.That(station.SetTicketStatus(emsp.StatusList()), Is.True, "the newer list was not taken");

            station.OperatorMaxKWh = 10;

            var (refused, _) = await smartphone.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);
            var (started, _) = await smartphone.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(refused?.Answer?.Reason,              Is.EqualTo("Revoked"));
                Assert.That(started?.Answer?.Started,             Is.True, started?.Answer?.InWords);
                Assert.That(station.LimitsKWh[started!.Ticket.Id], Is.EqualTo(10m), "not held to the operator's lower limit");
            }

        }

        #endregion


        #region BLEFramesCarryAMapWhole()

        /// <summary>
        /// A map in pieces of the MTU less three bytes, the first beginning
        /// with its length, big-endian - and whole again from them.
        /// </summary>
        [TestCase(23)]
        [TestCase(247)]
        public void BLEFramesCarryAMapWhole(Int32 MTU)
        {

            var map     = RandomNumberGenerator.GetBytes(9300);
            var pieces  = BLEFrames.Split(map, MTU);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(pieces.All(piece => piece.Length <= MTU - 3),     Is.True);
                Assert.That(pieces[0][..4],                                   Is.EqualTo(new Byte[] { 0x00, 0x00, 0x24, 0x54 }));
                Assert.That(BLEFrames.Join(pieces.SkipLast(1)),               Is.Null, "whole before the last piece");
                Assert.That(BLEFrames.Join(pieces),                           Is.EqualTo(map));
            }

        }

        #endregion

        #region AnAnswerOfAReasonNotKnownIsKept()

        /// <summary>
        /// An answer whose reason this phone does not know is kept as it came,
        /// and told the driver so.
        /// </summary>
        [Test]
        public void AnAnswerOfAReasonNotKnownIsKept()
        {

            var bytes = CBORValue.FromMap([
                            new (CBORValue.FromText("started"), CBORValue.FromBoolean(false)),
                            new (CBORValue.FromText("reason"),  CBORValue.FromText("TooHot"))
                        ]).ToByteArray();

            Assert.That(StationAnswer.TryParse(bytes, StationTransfer.Start, out var answer, out var error), Is.True, error);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(answer!.Started,  Is.False);
                Assert.That(answer.Reason,    Is.EqualTo("TooHot"));
                Assert.That(answer.InWords,   Does.Contain("\"TooHot\""));
                Assert.That(StationAnswer.TryParse([ 0xA0 ], StationTransfer.Start, out _, out error), Is.False);
                Assert.That(error,            Does.Contain("whether it started"));
                Assert.That(StationAnswer.TryParse(bytes, StationTransfer.Stop, out _, out error), Is.False, "an answer to a start taken for one to a stop");
                Assert.That(error,            Does.Contain("whether it stopped"));
            }

        }

        #endregion

    }

}
