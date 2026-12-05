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

using NUnit.Framework;

using cloud.charging.open.Smartphone.Provider;

#endregion

namespace cloud.charging.open.Smartphone.Tests
{

    /// <summary>
    /// The test vectors of the paper "Charging Tickets" (version 0.1,
    /// section 10): the payloads this phone writes, byte for byte as the
    /// EMSP's browser and server write them - with the public test key of
    /// RFC 6979, A.2.5, so that none of them can ever be good.
    /// </summary>
    [TestFixture]
    public class ChargingTicketVectorTests
    {

        #region Data

        private static readonly ECParameters TestKey = new () {
            Curve  = ECCurve.NamedCurves.nistP256,
            Q      = new ECPoint {
                         X = Convert.FromHexString("60FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB6"),
                         Y = Convert.FromHexString("7903FE1008B8BC99A41AE9E95628BC64F2F1B20C2D7E9F5177A3C294D4462299")
                     }
        };

        private static readonly Byte[]          Id         = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
        private static readonly DateTimeOffset  NotBefore  = DateTimeOffset.FromUnixTimeSeconds(1798761600);
        private static readonly DateTimeOffset  NotAfter   = DateTimeOffset.FromUnixTimeSeconds(1799366400);

        private const String Plain =
            "A761760262696450000102030405060708090A0B0C0D0E0F636578701A6B402700636B6579A4010220" +
            "0121582060FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB62258207903" +
            "FE1008B8BC99A41AE9E95628BC64F2F1B20C2D7E9F5177A3C294D4462299636E62661A6B36EC806374" +
            "79706E4368617267696E675469636B657464656D73706644452A474446";

        private const String WithLimits =
            "A861760262696450000102030405060708090A0B0C0D0E0F636578701A6B402700636B6579A4010220" +
            "0121582060FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB62258207903" +
            "FE1008B8BC99A41AE9E95628BC64F2F1B20C2D7E9F5177A3C294D4462299636E62661A6B36EC806374" +
            "79706E4368617267696E675469636B657464656D73706644452A474446666C696D697473A2636B5768" +
            "14676D696E757465731878";

        private const String WithConditions =
            "A961760262696450000102030405060708090A0B0C0D0E0F636578701A6B402700636B6579A4010220" +
            "0121582060FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB62258207903" +
            "FE1008B8BC99A41AE9E95628BC64F2F1B20C2D7E9F5177A3C294D4462299636E62661A6B36EC806374" +
            "79706E4368617267696E675469636B657464656D73706644452A474446666C696D697473A3626B57F9" +
            "49C0636B576814676D696E7574657318786A636F6E646974696F6E73A46463706F73816644452A4745" +
            "46656576736573826B44452A4745462A45322A316B44452A4745462A45322A326763757272656E7462" +
            "414369636F756E747269657382624445624154";

        #endregion


        #region ThePlainTicket()

        [Test]
        public void ThePlainTicket()
        {

            var payload = ChargingTickets.Payload(Id, "DE*GDF", TestKey, NotBefore, NotAfter);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Convert.ToHexString(payload),                   Is.EqualTo(Plain));
                Assert.That(Convert.ToHexString(SHA256.HashData(payload)),  Is.EqualTo("8C43BA2F9C03CB50A45592A4869AE7CB7B64B915355E2AF7A3FB05B965E85AD0"));
            }

        }

        #endregion

        #region TheTicketWithLimits()

        [Test]
        public void TheTicketWithLimits()
        {

            var payload = ChargingTickets.Payload(Id, "DE*GDF", TestKey, NotBefore, NotAfter, new TicketLimits(KWh: 20m, Minutes: 120));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Convert.ToHexString(payload),                   Is.EqualTo(WithLimits));
                Assert.That(Convert.ToHexString(SHA256.HashData(payload)),  Is.EqualTo("535775F9B99883666FA05F1071AE815CF180F791EF2AC954FB1A10BA0F109042"));
            }

        }

        #endregion

        #region TheTicketWithConditions()

        /// <summary>
        /// 11.5 kW as the half float F9 49C0, and the conditions in their
        /// deterministic order - cpos, evses, current, countries -, each list
        /// in the order given.
        /// </summary>
        [Test]
        public void TheTicketWithConditions()
        {

            var payload = ChargingTickets.Payload(Id, "DE*GDF", TestKey, NotBefore, NotAfter,
                                                  new TicketLimits(KWh: 20m, Minutes: 120, KW: 11.5m),
                                                  new TicketConditions("AC", [ "DE", "AT" ], [ "DE*GEF" ], [ "DE*GEF*E2*1", "DE*GEF*E2*2" ]));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Convert.ToHexString(payload),                   Is.EqualTo(WithConditions));
                Assert.That(Convert.ToHexString(SHA256.HashData(payload)),  Is.EqualTo("6FDC61CCC027A0AC7B81078C55E9B7033D9A753D0998594B66FDCC02F41CDED7"));
            }

        }

        #endregion

        #region ConditionsAsTheProviderSaysThem()

        /// <summary>
        /// The conditions the provider requires, as it says them with the
        /// account: a condition this phone does not know is kept as unknown,
        /// and no ticket can be written; an empty list is none.
        /// </summary>
        [Test]
        public void ConditionsAsTheProviderSaysThem()
        {

            var known    = TicketConditions.Parse(Newtonsoft.Json.Linq.JObject.Parse("""{ "current": "DC", "countries": [ "DE" ], "cpos": [], "evses": null }"""));
            var unknown  = TicketConditions.Parse(Newtonsoft.Json.Linq.JObject.Parse("""{ "countries": [ "DE" ], "tariff": "night" }"""));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(known.Current,                          Is.EqualTo("DC"));
                Assert.That(known.Countries,                        Is.EqualTo(new[] { "DE" }));
                Assert.That(known.CPOs,                             Is.Null);
                Assert.That(known.WhyNotWritable,                   Is.Null);
                Assert.That(known.InWords,                          Is.EqualTo("DC alone, in DE"));
                Assert.That(unknown.WhyNotWritable,                 Does.Contain("tariff"));
                Assert.That(TicketConditions.Parse(null).IsEmpty,   Is.True);
            }

        }

        #endregion

        #region AnEVSEOfAnotherCPOIsRuledOut()

        [Test]
        public void AnEVSEOfAnotherCPOIsRuledOut()
        {

            var conditions = new TicketConditions(CPOs: [ "DE*GEF" ]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(conditions.WhyNotAt("DE*GEF*E2*1"),                               Is.Null);
                Assert.That(conditions.WhyNotAt("de*gef*e2*1"),                               Is.Null);
                Assert.That(conditions.WhyNotAt("DE*ABC*E1"),                                 Does.Contain("DE*ABC"));
                Assert.That(new TicketConditions(EVSEs: [ "DE*GEF*E2*1" ]).WhyNotAt("DEGEFE21"), Is.Null);
                Assert.That(new TicketConditions(EVSEs: [ "DE*GEF*E2*1" ]).WhyNotAt("DE*GEF*E2*2"), Does.Contain("not at DE*GEF*E2*2"));
            }

        }

        #endregion

    }

}
