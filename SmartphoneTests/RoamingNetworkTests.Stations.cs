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

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.Smartphone.Charging;
using cloud.charging.open.Smartphone.Provider;

#endregion

namespace cloud.charging.open.Smartphone.Tests
{

    /// <summary>
    /// A session a station of the roaming network started offline on a ticket
    /// shown to it: at its EVSE as the map knows it, the proof of its station
    /// checked, so that the signed values its meter signs and the station
    /// indicates are checked with the key that proof gives - its
    /// identification the ticket's id, or under OCPP 1.6 the first 20
    /// characters of it -, and a wrong one before the end stops the charge at
    /// the station.
    /// </summary>
    public partial class RoamingNetworkTests
    {

        #region (helpers)

        /// <summary>
        /// The roaming network, an account at the stand-in e-mobility provider
        /// with tickets kept for a station offline, the DC station checked on
        /// the map, and the DC station itself, offline, holding the provider's
        /// issuers and its status list: and a session it started on one of the
        /// tickets.
        /// </summary>
        private async Task<(TestStation Station, StationResult Started)> StartedAtTheDCStation()
        {

            emsp = await TestEMSP.Start();

            var admin   = await WithTheRoamingNetwork();
            var driver  = await SignedInAs(User_Id.Parse("driver1"), "driver");

            var (status, signedUp) = await Send(admin, HttpMethod.Post, "api/v1/provider/signup", new { url = emsp.URL, username = "phone1", email = "phone1@example.org" });

            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), signedUp.ToString());

            (status, var check) = await Send(driver, HttpMethod.Get, $"api/v1/map/locations/{TestRoamingNetwork.PoolId}/check");

            Assert.That(check["verified"]!.Value<Boolean>(), Is.True, check.ToString());

            emsp.Offline = new JObject(new JProperty("limits",        new JObject(new JProperty("maxKWh", 20))),
                                       new JProperty("validityDays",  7),
                                       new JProperty("count",         1),
                                       new JProperty("notBefore",     OfflineProfile.StartOfDayUTC));

            var (kept, notKept) = await smartphone!.KeepOfflineTicketsAsync();

            Assert.That(kept.Count, Is.EqualTo(1), notKept);

            var station = new TestStation();
            station.SetTicketIssuers(emsp.IssuerCertificates);

            Assert.That(station.SetTicketStatus(emsp.StatusList()), Is.True, "the station took no status list");

            var (started, notStarted) = await smartphone.StartAtStationAsync(station, TestRoamingNetwork.DCEVSE, [ station.Root ]);

            Assert.That(started?.Session,                       Is.Not.Null, notStarted);
            Assert.That(started!.Session!.Evidence,             Is.Not.Null, "no proof of the station kept with the session");
            Assert.That(started.Session.AtStation?.PriceKnown,  Is.True);

            return (station, started);

        }

        /// <summary>
        /// A time a little after the one before: the times of a meter's
        /// readings, one after the other.
        /// </summary>
        private static async Task<DateTimeOffset> Later()
        {
            await Task.Delay(15);
            return DateTimeOffset.UtcNow;
        }

        #endregion


        #region AStationsMeterValuesOfAnIdTagAreChecked()

        /// <summary>
        /// The station started the transaction under OCPP 1.6, its idTag the
        /// first 20 characters of the ticket's id: the meter's signed values
        /// name those, and are of the session all the same - each checked with
        /// the key of the meter the proof of the station gives, and holding.
        /// </summary>
        [Test]
        public async Task AStationsMeterValuesOfAnIdTagAreChecked()
        {

            var (station, started)  = await StartedAtTheDCStation();
            var idTag               = started.Ticket.Id.ToLowerInvariant()[..20];

            // Measured once the keys of the network were trusted: what attests
            // the meter's key holds from then on.
            station.Indicate(TestRoamingNetwork.OCMF(network!.DCMeter, TestRoamingNetwork.DCMeterSerial, idTag, (await Later(), "B", 1000m)));
            station.Indicate(TestRoamingNetwork.OCMF(network.DCMeter,  TestRoamingNetwork.DCMeterSerial, idTag, (await Later(), "C", 1006m)));
            station.Indicate(TestRoamingNetwork.OCMF(network.DCMeter,  TestRoamingNetwork.DCMeterSerial, idTag, (await Later(), "E", 1011.5m)));

            // Out of reach after them, whatever they made of the session: following ends.
            station.OutOfReach();

            var (session, notFollowed) = await smartphone!.FollowStationAsync(station, started.Session!.Id, [ station.Root ]);

            Assert.That(session, Is.Not.Null, notFollowed);

            var now = DateTimeOffset.UtcNow;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(session!.StatusAt(now),                           Is.EqualTo(ChargingSessionStatus.Finished));
                Assert.That(session.EnergyAt(now),                            Is.EqualTo(11.5m));
                Assert.That(session.LiveLink?.Start?.Holds,                   Is.True,  session.LiveLink?.Start?.Error);
                Assert.That(session.LiveLink?.End?.Holds,                     Is.True,  session.LiveLink?.End?.Error);
                Assert.That(session.LiveLink?.Signed.All(value => value.Check?.Holds == true), Is.True, "a value of the idTag that does not hold");
                Assert.That(session.LiveLink?.Refused,                        Is.False);
                Assert.That(station.Stopped,                                  Is.Empty);
            }

        }

        #endregion

        #region AWrongMeterValueStopsTheChargeAtTheStation()

        /// <summary>
        /// A signed value before the end that is of another session - it names
        /// another identification - is a wrong one: this phone stops the
        /// session, and the charge at the station, in reach; its bill is to be
        /// disputed at the e-mobility provider.
        /// </summary>
        [Test]
        public async Task AWrongMeterValueStopsTheChargeAtTheStation()
        {

            var (station, started)  = await StartedAtTheDCStation();
            var id                  = started.Ticket.Id.ToLowerInvariant();

            station.Indicate(TestRoamingNetwork.OCMF(network!.DCMeter, TestRoamingNetwork.DCMeterSerial, id,                   (await Later(), "B", 1000m)));
            station.Indicate(TestRoamingNetwork.OCMF(network.DCMeter,  TestRoamingNetwork.DCMeterSerial, "of-another-session", (await Later(), "C", 1006m)));
            station.OutOfReach();

            var (session, notFollowed) = await smartphone!.FollowStationAsync(station, started.Session!.Id, [ station.Root ]);

            Assert.That(session, Is.Not.Null, notFollowed);

            var json = smartphone.SessionJSON(session!, DateTimeOffset.UtcNow);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(session!.StatusAt(DateTimeOffset.UtcNow),         Is.EqualTo(ChargingSessionStatus.Stopped));
                Assert.That(session.LiveLink?.Start?.Holds,                   Is.True,  session.LiveLink?.Start?.Error);
                Assert.That(session.LiveLink?.Refused,                        Is.True);
                Assert.That(session.LiveLink?.RefusedBecause,                 Does.Contain("of-another-session").And.Contain("the station started this session on the ticket"));
                Assert.That(station.Stopped,                                  Is.EqualTo(new[] { id }), "the charge at the station was not stopped");
                Assert.That(json["status"]?.Value<String>(),                  Is.EqualTo("stopped"), json.ToString());
                Assert.That(json["stoppedBecause"]?.Value<String>(),          Does.Contain("of-another-session"), json.ToString());
                Assert.That(smartphone.Sessions.Active(DateTimeOffset.UtcNow), Is.Empty);
            }

        }

        #endregion

    }

}
