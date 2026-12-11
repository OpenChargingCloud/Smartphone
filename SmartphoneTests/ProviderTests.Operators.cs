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

using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.Smartphone.Provider;

#endregion

namespace cloud.charging.open.Smartphone.Tests
{

    /// <summary>
    /// The roots of the CPOs an EMSP knows on a phone (Charging Tickets 0.4,
    /// §10.2, §10.5 and §13): read with the tickets and again with every
    /// status list, kept; a station whose challenge leads to one of the roots
    /// of its CPO is proven there and then, offline too; one of a CPO the
    /// phone holds no root of is shown the ticket all the same, and its
    /// challenge checked once the phone reads the roots again - a challenge
    /// that does not hold told to the driver.
    /// </summary>
    public partial class ProviderTests
    {

        #region TheRootsOfTheCPOsProveAStationThereAndThen()

        /// <summary>
        /// The roots the EMSP gives with the tickets prove the station of its
        /// CPO at the start, with no roots handed to the start; they are kept,
        /// and read back after a restart.
        /// </summary>
        [Test]
        public async Task TheRootsOfTheCPOsProveAStationThereAndThen()
        {

            var station = new TestStation();

            emsp!.Operators.Add(("DE*GEF", station.RootCertificate, null));

            await WithOfflineTickets(Station: station);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(emsp.OperatorReads,                     Is.GreaterThanOrEqualTo(1));
                Assert.That(smartphone!.OperatorRoots?.CPOs,        Is.EqualTo(new[] { "DE*GEF" }));
                Assert.That(smartphone.OperatorRoots?.Roots[0].KeyId, Has.Length.EqualTo(64));
            }

            var (result, error) = await smartphone.StartAtStationAsync(station, "DE*GEF*E2*1");

            Assert.That(result?.Session, Is.Not.Null, error);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result!.Challenge.Proven,               Is.True, "not proven by the roots the EMSP gave");
                Assert.That(result.Session!.AtStation?.Proven,      Is.True);
                Assert.That(result.Session.AtStation?.CheckedAt,    Is.Null, "proven at the start, not afterwards");
            }

            await smartphone.DisposeAsync();
            smartphone = null;

            await TestPorts.StartedOnFreshPorts(SmartphoneFrom);

            Assert.That(smartphone!.OperatorRoots?.CPOs,            Is.EqualTo(new[] { "DE*GEF" }), "the roots were not kept");

        }

        #endregion

        #region AStationOfAKnownCPOThatLeadsToNoneOfItsRootsIsShownNoTicket()

        /// <summary>
        /// A station of a CPO the phone holds roots of, whose chain leads to
        /// none of them, is none of that CPO's: it is shown no ticket.
        /// </summary>
        [Test]
        public async Task AStationOfAKnownCPOThatLeadsToNoneOfItsRootsIsShownNoTicket()
        {

            emsp!.Operators.Add(("DE*GEF", new TestStation().RootCertificate, null));

            var (_, station) = await WithOfflineTickets();

            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result,                                 Is.Null);
                Assert.That(error,                                  Does.Contain("not one of an operator"));
                Assert.That(smartphone.OfflineTickets().Count,      Is.EqualTo(3), "a ticket was shown");
            }

        }

        #endregion

        #region AStationIsProvenAfterwardsOnceTheRootsAreRead()

        /// <summary>
        /// A station of a CPO the phone holds no root of is shown the ticket,
        /// not proven; once the EMSP gives the CPO's root with the next status
        /// list, the challenge kept is checked, and the station proven.
        /// </summary>
        [Test]
        public async Task AStationIsProvenAfterwardsOnceTheRootsAreRead()
        {

            var (_, station) = await WithOfflineTickets();

            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1");

            Assert.That(result?.Session, Is.Not.Null, error);
            Assert.That(result!.Challenge.Proven, Is.False);

            emsp!.Operators.Add(("DE*GEF", station.RootCertificate, null));

            var (_, notRead) = await smartphone.TicketStatusFromProviderAsync();

            var session = smartphone.Sessions.Get(result.Session!.Id);
            var json    = smartphone.SessionJSON(session!, DateTimeOffset.UtcNow);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(notRead,                                            Is.Null);
                Assert.That(session!.AtStation?.Proven,                         Is.True, "not proven afterwards");
                Assert.That(session.AtStation?.CheckedAt,                       Is.Not.Null);
                Assert.That(session.AtStation?.DoesNotHold,                     Is.Null);
                Assert.That(json["station"]?["proven"]?.Value<Boolean>(),       Is.True, json.ToString());
                Assert.That(json["station"]?["checkedAt"],                      Is.Not.Null, json.ToString());
            }

        }

        #endregion

        #region AChallengeThatDoesNotHoldAfterwardsIsTold()

        /// <summary>
        /// A station of a CPO the phone holds no root of is shown the ticket;
        /// once the EMSP gives roots of that CPO the station's chain leads to
        /// none of, the challenge does not hold: the session says so, and it is
        /// not checked again.
        /// </summary>
        [Test]
        public async Task AChallengeThatDoesNotHoldAfterwardsIsTold()
        {

            var (_, station) = await WithOfflineTickets();

            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1");

            Assert.That(result?.Session, Is.Not.Null, error);

            emsp!.Operators.Add(("DE*GEF", new TestStation().RootCertificate, null));

            await smartphone.TicketStatusFromProviderAsync();

            var session = smartphone.Sessions.Get(result!.Session!.Id);
            var json    = smartphone.SessionJSON(session!, DateTimeOffset.UtcNow);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(session!.AtStation?.Proven,                         Is.False);
                Assert.That(session.AtStation?.DoesNotHold,                     Does.Contain("not one of its operator's"));
                Assert.That(session.AtStation?.CheckedAt,                       Is.Not.Null);
                Assert.That(json["station"]?["doesNotHold"]?.Value<String>(),   Does.Contain("not one of its operator's"), json.ToString());
            }

            // Checked once: the right root given afterwards proves nothing any more.
            emsp.Operators.Add(("DE*GEF", station.RootCertificate, null));

            await smartphone.TicketStatusFromProviderAsync();

            Assert.That(smartphone.Sessions.Get(result.Session.Id)?.AtStation?.Proven, Is.False);

        }

        #endregion

        #region AStationOfACPOTheEMSPDoesNotKnowStaysNotProven()

        /// <summary>
        /// Roots of other CPOs alone prove nothing of a station: it is shown
        /// the ticket, not proven, and stays so as long as the EMSP gives no
        /// root of its CPO. Neither is a station whose key has no certificate
        /// proven by roots of its CPO: it holds no chain to check.
        /// </summary>
        [Test]
        public async Task AStationOfACPOTheEMSPDoesNotKnowStaysNotProven()
        {

            emsp!.Operators.Add(("DE*XYZ", new TestStation().RootCertificate, null));

            var (_, station) = await WithOfflineTickets();

            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1");

            Assert.That(result?.Session, Is.Not.Null, error);
            Assert.That(result!.Challenge.Proven, Is.False);

            await smartphone.TicketStatusFromProviderAsync();

            var session = smartphone.Sessions.Get(result.Session!.Id);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(session!.AtStation?.Proven,                         Is.False);
                Assert.That(session.AtStation?.CheckedAt,                       Is.Null, "checked against roots of other CPOs");
                Assert.That(session.AtStation?.IsToBeChecked,                   Is.True);
            }

            // A station without a certificate, of a CPO the phone holds roots of.
            emsp.Operators.Add(("DE*GEF", station.RootCertificate, null));
            station.Certified = false;

            var (uncertified, notStarted) = await smartphone.StartAtStationAsync(station, "DE*GEF*E2*2");

            Assert.That(uncertified?.Session, Is.Not.Null, notStarted);

            await smartphone.TicketStatusFromProviderAsync();

            var kidOnly = smartphone.Sessions.Get(uncertified!.Session!.Id);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(kidOnly!.AtStation?.Proven,                         Is.False);
                Assert.That(kidOnly.AtStation?.CheckedAt,                       Is.Null);
                Assert.That(kidOnly.AtStation?.DoesNotHold,                     Is.Null);
            }

        }

        #endregion

        #region RootsThatDoNotHoldAreLeftOut(Misbehave)

        /// <summary>
        /// A root named by a "kid" that is not its certificate's, and one over
        /// - its "notAfter" passed -, prove nothing: the station is not proven,
        /// and shown the ticket all the same.
        /// </summary>
        [TestCase("operatorsWithOtherKid")]
        [TestCase("over")]
        public async Task RootsThatDoNotHoldAreLeftOut(String Misbehave)
        {

            var station = new TestStation();

            emsp!.Operators.Add(("DE*GEF", station.RootCertificate, Misbehave == "over" ? DateTimeOffset.UtcNow.AddMinutes(-1) : null));

            if (Misbehave != "over")
                emsp.Misbehave = Misbehave;

            await WithOfflineTickets(Station: station);

            var (result, error) = await smartphone!.StartAtStationAsync(station, "DE*GEF*E2*1");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result?.Answer?.Started,                            Is.True, error);
                Assert.That(result?.Challenge.Proven,                           Is.False, "proven by a root that does not hold");
                Assert.That(smartphone.OperatorRoots?.Roots,                    Misbehave == "over" ? Has.Count.EqualTo(1) : Is.Empty);
            }

        }

        #endregion

        #region AnEMSPThatGivesNoRootsLeavesThoseReadBefore()

        /// <summary>
        /// An EMSP that does not say the roots of its CPOs - as one from before
        /// Charging Tickets 0.4, §13 - leaves those read before: the status
        /// list is read all the same.
        /// </summary>
        [Test]
        public async Task AnEMSPThatGivesNoRootsLeavesThoseReadBefore()
        {

            var station = new TestStation();

            emsp!.Operators.Add(("DE*GEF", station.RootCertificate, null));

            await WithOfflineTickets(Station: station);

            emsp.Misbehave = "noOperators";

            var (list, error) = await smartphone!.TicketStatusFromProviderAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(list,                                               Is.Not.Null, error);
                Assert.That(smartphone.OperatorRoots?.CPOs,                     Is.EqualTo(new[] { "DE*GEF" }));
            }

            var (result, notStarted) = await smartphone.StartAtStationAsync(station, "DE*GEF*E2*1");

            Assert.That(result?.Challenge.Proven, Is.True, notStarted);

        }

        #endregion

    }

}
