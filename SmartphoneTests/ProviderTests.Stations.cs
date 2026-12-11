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

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using cloud.charging.open.Smartphone.Charging;
using cloud.charging.open.Smartphone.Provider;

#endregion

namespace cloud.charging.open.Smartphone.Tests
{

    /// <summary>
    /// The charging session a station offline started on a ticket shown to
    /// it: kept from the station's answer on, at its EVSE as the map knows
    /// it - or by its id alone, its price unknown -, its meter's signed
    /// values those the station indicates while the phone is in reach, and
    /// stopped at the station alone.
    /// </summary>
    public partial class ProviderTests
    {

        #region (helpers)

        /// <summary>
        /// A meter value in OCMF of the session on the given ticket: its
        /// identification the ticket's id, as the station started with it.
        /// </summary>
        private static String SignedValue(Org.BouncyCastle.Crypto.Parameters.ECPrivateKeyParameters  Meter,
                                          String                                                    TicketId,
                                          DateTimeOffset                                            At,
                                          String                                                    Transaction,
                                          Decimal                                                   EnergyKWh)

            => TestRoamingNetwork.OCMF(Meter, TestRoamingNetwork.DCMeterSerial, TicketId, (At, Transaction, EnergyKWh));

        #endregion


        #region AStationStartIsASessionStoppedThereAlone()

        /// <summary>
        /// The station started: a session, charging from its answer on, of the
        /// ticket and the station - at an EVSE the map does not know, by its id
        /// alone, its price unknown. Not stopped through this phone's pages:
        /// at the station, which stops the session.
        /// </summary>
        [Test]
        public async Task AStationStartIsASessionStoppedThereAlone()
        {

            var (_, station)    = await WithOfflineTickets();
            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(result?.Session, Is.Not.Null, error);

            var session  = result!.Session!;
            var json     = smartphone.SessionJSON(session, DateTimeOffset.UtcNow);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(session.StatusAt(DateTimeOffset.UtcNow),        Is.EqualTo(ChargingSessionStatus.Charging));
                Assert.That(session.IsSimulated,                            Is.False);
                Assert.That(session.EVSEId,                                 Is.EqualTo("DE*GEF*E2*1"));
                Assert.That(session.StartedBy,                              Is.EqualTo(Smartphone.AtTheStation));
                Assert.That(session.Ticket?.Id,                             Is.EqualTo(result.Ticket.Id));
                Assert.That(session.AtStation?.Station,                     Is.EqualTo(station.Id));
                Assert.That(session.AtStation?.Proven,                      Is.True);
                Assert.That(session.AtStation?.PriceKnown,                  Is.False, "a price of a station the map does not know");
                Assert.That(session.AtStation?.Request,                     Is.EqualTo(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(result.Ticket.Start!)).ToLowerInvariant()));
                Assert.That(session.LiveLink?.PaymentReference,             Is.EqualTo(result.Ticket.Id));
                Assert.That(json["status"]?.Value<String>(),                Is.EqualTo("charging"), json.ToString());
                Assert.That(json["station"]?["station"]?.Value<String>(),   Is.EqualTo(station.Id), json.ToString());
                Assert.That(json["cost"]?["known"]?.Value<Boolean>(),       Is.False, json.ToString());
                Assert.That(json["ticket"]?["id"]?.Value<String>(),         Is.EqualTo(result.Ticket.Id), json.ToString());
                Assert.That(smartphone.Sessions.Get(session.Id),            Is.Not.Null, "not kept");
            }

            var throughThePage = await smartphone.StopChargingAsync(session.Id, "driver");

            Assert.That(throughThePage.Error, Does.Contain("stopped there"));

            var (stopped, notStopped) = await smartphone.StopAtStationAsync(station, result.Ticket.Id, [ station.Root ]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(stopped?.Session,                                         Is.Not.Null, notStopped);
                Assert.That(stopped?.Session?.StatusAt(DateTimeOffset.UtcNow),        Is.EqualTo(ChargingSessionStatus.Stopped));
                Assert.That(stopped?.Session?.StoppedBy,                              Is.EqualTo(Smartphone.AtTheStation));
                Assert.That(smartphone.Sessions.Get(session.Id)?.IsActiveAt(DateTimeOffset.UtcNow), Is.False);
            }

        }

        #endregion

        #region AStationOnTheMapGivesTheSessionItsPrice()

        /// <summary>
        /// At an EVSE the map knows: the session is at its location, of its
        /// price.
        /// </summary>
        [Test]
        public async Task AStationOnTheMapGivesTheSessionItsPrice()
        {

            var (_, station)  = await WithOfflineTickets();

            station.EVSEs     = [ "DE*SST*E2001*1" ];

            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*SST*E2001*1", [ station.Root ]);

            Assert.That(result?.Session, Is.Not.Null, error);

            var json = smartphone.SessionJSON(result!.Session!, DateTimeOffset.UtcNow);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Session!.LocationId,               Is.EqualTo("DEMO-JENA-HOLZMARKT"));
                Assert.That(result.Session.EVSEUid,                   Is.EqualTo("1"));
                Assert.That(result.Session.AtStation?.PriceKnown,     Is.True);
                Assert.That(result.Session.PricePerKWh,               Is.GreaterThan(0m));
                Assert.That(json["cost"]?["known"],                   Is.Null, json.ToString());
            }

        }

        #endregion

        #region TheStationsMeterValuesAreKeptToTheEnd()

        /// <summary>
        /// The meter's signed values the station indicates, kept with the
        /// session - something indicated that is none left aside -, what it
        /// charged what they say; finished once the meter signed the end.
        /// Without a proof of the station, none of them could be checked.
        /// </summary>
        [Test]
        public async Task TheStationsMeterValuesAreKeptToTheEnd()
        {

            var (_, station)    = await WithOfflineTickets();
            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(result?.Session, Is.Not.Null, error);

            var meter  = TestRoamingNetwork.NewMeterKey();
            var id     = result!.Ticket.Id;
            var at     = DateTimeOffset.UtcNow.AddMinutes(-30);

            station.Indicate     (SignedValue(meter, id, at,                 "B", 1000m));
            station.IndicateBytes([ 0xA0 ]);
            station.Indicate     (SignedValue(meter, id, at.AddMinutes(10),  "C", 1005m));
            station.Indicate     (SignedValue(meter, id, at.AddMinutes(20),  "E", 1012.5m));
            station.OutOfReach   ();

            var (session, notFollowed) = await smartphone.FollowStationAsync(station, result.Session!.Id, [ station.Root ]);

            Assert.That(session, Is.Not.Null, notFollowed);

            var now = DateTimeOffset.UtcNow;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(session!.StatusAt(now),                           Is.EqualTo(ChargingSessionStatus.Finished));
                Assert.That(session.EnergyAt(now),                            Is.EqualTo(12.5m));
                Assert.That(session.LiveLink?.Signed.Count,                   Is.EqualTo(3));
                Assert.That(session.LiveLink?.LastTransport,                  Is.EqualTo("BLE"));
                Assert.That(session.LiveLink?.Start?.Holds,                   Is.Null);
                Assert.That(session.LiveLink?.Start?.Error,                   Does.Contain("no proof"));
                Assert.That(session.LiveLink?.EndedBecause,                   Does.Contain("end of the transaction"));
            }

        }

        #endregion

        #region AStationOutOfReachChargesOn()

        /// <summary>
        /// The station out of reach before its meter signed the end: the
        /// session charges on, what came kept.
        /// </summary>
        [Test]
        public async Task AStationOutOfReachChargesOn()
        {

            var (_, station)    = await WithOfflineTickets();
            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(result?.Session, Is.Not.Null, error);

            station.Indicate  (SignedValue(TestRoamingNetwork.NewMeterKey(), result!.Ticket.Id, DateTimeOffset.UtcNow.AddMinutes(-5), "B", 1000m));
            station.OutOfReach("The connection was lost.");

            var (session, notFollowed) = await smartphone.FollowStationAsync(station, result.Session!.Id);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(notFollowed,                                      Is.Null);
                Assert.That(session?.StatusAt(DateTimeOffset.UtcNow),         Is.EqualTo(ChargingSessionStatus.Charging));
                Assert.That(session?.LiveLink?.Signed.Count,                  Is.EqualTo(1));
            }

        }

        #endregion

        #region AChargeOverAlreadyStopsTheSession()

        /// <summary>
        /// A stop the station answers "NotCharging" - unplugged, or at its
        /// limit -: the session is over all the same.
        /// </summary>
        [Test]
        public async Task AChargeOverAlreadyStopsTheSession()
        {

            var (_, station)    = await WithOfflineTickets();
            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(result?.Session, Is.Not.Null, error);

            station.End(result!.Ticket.Id);

            var (stopped, notStopped) = await smartphone.StopAtStationAsync(station, result.Ticket.Id, [ station.Root ]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(stopped?.Answer?.Reason,                              Is.EqualTo(StationAnswer.NotCharging), notStopped);
                Assert.That(stopped?.Session?.IsActiveAt(DateTimeOffset.UtcNow),  Is.False);
            }

        }

        #endregion

        #region AStartAtTheSameEVSEEndsTheSessionBefore()

        /// <summary>
        /// The station started again at the EVSE of a session whose end this
        /// phone never learned: that one is over, stopped by the station.
        /// </summary>
        [Test]
        public async Task AStartAtTheSameEVSEEndsTheSessionBefore()
        {

            var (_, station)   = await WithOfflineTickets();
            var (first, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(first?.Session, Is.Not.Null, error);

            var (second, error2) = await smartphone.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(second?.Session, Is.Not.Null, error2);

            var before = smartphone.Sessions.Get(first!.Session!.Id)!;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(before.StatusAt(DateTimeOffset.UtcNow),                    Is.EqualTo(ChargingSessionStatus.Stopped));
                Assert.That(before.StoppedBy,                                          Does.Contain(station.Id));
                Assert.That(second!.Session!.StatusAt(DateTimeOffset.UtcNow),          Is.EqualTo(ChargingSessionStatus.Charging));
                Assert.That(smartphone.Sessions.Active(DateTimeOffset.UtcNow).Count,   Is.EqualTo(1));
            }

        }

        #endregion

        #region ASessionAtAStationIsKeptAsItWas()

        /// <summary>
        /// What the store keeps of a session at a station is read as it was,
        /// from its file - of an EVSE known by its id alone as well.
        /// </summary>
        [Test]
        public async Task ASessionAtAStationIsKeptAsItWas()
        {

            var (_, station)    = await WithOfflineTickets();
            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(result?.Session, Is.Not.Null, error);

            var store  = new ChargingSessions(smartphone.Sessions.FilePath);
            var read   = store.Get(result!.Session!.Id);

            Assert.That(read, Is.Not.Null, String.Join(" ", store.ReadProblems));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(read!.AtStation,                                  Is.EqualTo(result.Session.AtStation));
                Assert.That(read.StatusAt(DateTimeOffset.UtcNow),             Is.EqualTo(ChargingSessionStatus.Charging));
                Assert.That(read.LiveLink?.PaymentReference,                  Is.EqualTo(result.Ticket.Id));
                Assert.That(read.Ticket?.Id,                                  Is.EqualTo(result.Ticket.Id));
            }

        }

        #endregion

        #region ASessionAtAStationNotHeardOfForLongIsOver()

        /// <summary>
        /// The phone walked away before the meter signed the end, and heard
        /// nothing of the station since: once that is as long as
        /// <see cref="ChargingSession.StationSilence"/>, the session is over as
        /// far as this phone can tell - no longer active at its EVSE, a start
        /// there stopping nothing -, and a signed value that comes later makes
        /// it charge again.
        /// </summary>
        [Test]
        public async Task ASessionAtAStationNotHeardOfForLongIsOver()
        {

            var (_, station)    = await WithOfflineTickets();
            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1", [ station.Root ]);

            Assert.That(result?.Session, Is.Not.Null, error);

            var meter  = TestRoamingNetwork.NewMeterKey();
            var id     = result!.Ticket.Id;

            station.Indicate  (SignedValue(meter, id, DateTimeOffset.UtcNow.AddMinutes(-5), "B", 1000m));
            station.OutOfReach();

            var (session, notFollowed) = await smartphone.FollowStationAsync(station, result.Session!.Id);

            Assert.That(session?.LiveLink?.LastUpdateAt, Is.Not.Null, notFollowed);

            var heard   = session!.LiveLink!.LastUpdateAt!.Value;
            var before  = heard + ChargingSession.StationSilence - TimeSpan.FromMinutes(1);
            var after   = heard + ChargingSession.StationSilence;
            var json    = smartphone.SessionJSON(session, after);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(session.StatusAt(before),                         Is.EqualTo(ChargingSessionStatus.Charging));
                Assert.That(session.SilentSince(before),                      Is.Null);
                Assert.That(session.StatusAt(after),                          Is.EqualTo(ChargingSessionStatus.Finished));
                Assert.That(session.SilentSince(after),                       Is.EqualTo(heard));
                Assert.That(session.EndedAt(after),                           Is.EqualTo(heard));
                Assert.That(session.IsActiveAt(after),                        Is.False);
                Assert.That(json["status"]?.Value<String>(),                  Is.EqualTo("finished"), json.ToString());
                Assert.That(json["station"]?["silentSince"]?.Value<String>(), Is.EqualTo(heard.ToString("o")), json.ToString());
                Assert.That(smartphone.SessionJSON(session, before)["station"]?["silentSince"], Is.Null);
            }

            // Heard of again: it charges on.
            var again = session with { LiveLink = session.LiveLink.WithUpdate(after, "BLE", station.Id, "OCMF", [ SignedValue(meter, id, after, "C", 1004m) ]) };

            Assert.That(again.StatusAt(after.AddMinutes(1)),                  Is.EqualTo(ChargingSessionStatus.Charging));

            // Not heard of since a start alone, nothing indicated: over all the same.
            var (second, error2) = await smartphone.StartAtStationAsync(station, "DE*GEF*E2*2", [ station.Root ]);

            Assert.That(second?.Session, Is.Not.Null, error2);

            var startedAt = second!.Session!.LiveLink!.HandedOverAt;

            Assert.That(second.Session.StatusAt(startedAt + ChargingSession.StationSilence), Is.EqualTo(ChargingSessionStatus.Finished));
            Assert.That(second.Session.SilentSince(startedAt + ChargingSession.StationSilence), Is.EqualTo(startedAt));

        }

        #endregion

        #region AMeterValueOfAStationIsOneOCMFDocument()

        [Test]
        public void AMeterValueOfAStationIsOneOCMFDocument()
        {

            const String text = "OCMF|{\"FV\":\"1.0\"}|{\"SD\":\"00\"}";

            using (Assert.EnterMultipleScope())
            {
                Assert.That(StationMeterValue.TryParse(StationMeterValue.ToBytes(text), out var read, out var error), Is.True, error);
                Assert.That(read,                                                                     Is.EqualTo(text));
                Assert.That(StationMeterValue.TryParse(StationMeterValue.ToBytes("no OCMF"), out _, out error), Is.False);
                Assert.That(error,                                                                    Does.Contain("no OCMF"));
                Assert.That(StationMeterValue.TryParse([ 0xA0 ], out _, out error),                   Is.False);
            }

        }

        #endregion

    }

}
