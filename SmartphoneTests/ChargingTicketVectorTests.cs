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

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using Org.BouncyCastle.Pkcs;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.Smartphone.Provider;
using org.GraphDefined.Vanaheimr.COSE;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

#endregion

namespace cloud.charging.open.Smartphone.Tests
{

    /// <summary>
    /// The test vectors of the paper "Charging Tickets" (version 0.2,
    /// section 11): the payloads this phone writes, byte for byte as the
    /// EMSP's browser and server write them - with the public test key of
    /// RFC 6979, A.2.5, and the composite of ML-DSA-44 and Ed25519 whose
    /// private key is 64 zero bytes, so that none of them can ever be good.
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

        #region TheTicketOfVersion3OfACompositeKey()

        /// <summary>
        /// The fourth: the third, of version 3, its key the composite whose
        /// private key is 64 zero bytes - the ML-DSA-44 key of the seed of 32
        /// zero bytes, then the Ed25519 key of 32 zero bytes -, written
        /// { 1: 7, 3: -58, -1: the 1344 bytes }.
        /// </summary>
        [Test]
        public void TheTicketOfVersion3OfACompositeKey()
        {

            var compositeKey  = CompositeMLDsaPrivateKeyParameters.FromEncoding(CompositeMLDsaParameters.MLDsa44Ed25519, new Byte[64]);
            var key           = SigningKey.FromPKCS8(compositeKey.ToPrivateKeyInfo().GetDerEncoded());
            var publicKey     = compositeKey.GetPublicKey().GetEncoded();

            var payload       = ChargingTickets.Payload(Id, "DE*GDF", key, NotBefore, NotAfter,
                                                        new TicketLimits(KWh: 20m, Minutes: 120, KW: 11.5m),
                                                        new TicketConditions("AC", [ "DE", "AT" ], [ "DE*GEF" ], [ "DE*GEF*E2*1", "DE*GEF*E2*2" ]));

            // The third vector, with 03 for v and the composite for its key.
            var third         = Convert.FromHexString(WithConditions);
            var keyOfThird    = Convert.FromHexString("A40102200121582060FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB62258207903" +
                                                      "FE1008B8BC99A41AE9E95628BC64F2F1B20C2D7E9F5177A3C294D4462299");
            var at            = third.AsSpan().IndexOf(keyOfThird);
            var expected      = (Byte[]) [ .. third[..at], .. Convert.FromHexString("A30107033839205905 40".Replace(" ", "")), .. publicKey, .. third[(at + keyOfThird.Length)..] ];
            expected[3]       = 0x03;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(key.Algorithm,                                    Is.EqualTo(SigningKey.Composite));
                Assert.That(publicKey,                                        Has.Length.EqualTo(1344));
                Assert.That(Convert.ToHexString(SHA256.HashData(publicKey)),  Is.EqualTo("B930F85DD9BE4A043A2886286E6DEC21CBDD88F8E9D9AA57075F2B7C8C08AD32"));
                Assert.That(payload,                                          Has.Length.EqualTo(1544));
                Assert.That(Convert.ToHexString(payload),                     Is.EqualTo(Convert.ToHexString(expected)));
                Assert.That(Convert.ToHexString(SHA256.HashData(payload)),    Is.EqualTo("421C802B2D93F9D47388BC15648F350CD2490BEC0FD54FD892410030369B64D3"));
            }

        }

        #endregion

        #region AKeyOfVersion2IsOnP256()

        /// <summary>
        /// A ticket of version 2 is of a key on P-256: a composite key is
        /// refused there, as an old reader would not know it.
        /// </summary>
        [Test]
        public void AKeyOfVersion2IsOnP256()
        {

            var composite  = SigningKey.New(SigningKey.Composite);
            var p256       = SigningKey.New(SigningKey.ES256);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => ChargingTickets.Payload(Id, "DE*GDF", composite, NotBefore, NotAfter, Version: 2), Throws.ArgumentException);
                Assert.That(CBORValue.Parse(ChargingTickets.Payload(Id, "DE*GDF", p256, NotBefore, NotAfter, Version: 2)).TryGetValue(CBORValue.FromText("v"), out var v) && v.AsInt64() == 2, Is.True);
            }

        }

        #endregion

        #region KeysOfBothAlgorithmsAreKeptAndCertified()

        /// <summary>
        /// A key of either algorithm is kept as PKCS#8 and read again as it
        /// was; one on P-256 kept as the phone kept it before, by .NET, is read
        /// with the same thumbprint, the SHA-256 of the SubjectPublicKeyInfo
        /// .NET writes; and a request for a certificate is signed by the key it
        /// names - by both halves, for the composite.
        /// </summary>
        [Test]
        public void KeysOfBothAlgorithmsAreKeptAndCertified()
        {

            using var dotnet  = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var old           = SigningKey.FromPEM(dotnet.ExportPkcs8PrivateKeyPem());

            using (Assert.EnterMultipleScope())
            {

                Assert.That(old.Algorithm,             Is.EqualTo(SigningKey.ES256));
                Assert.That(old.SubjectPublicKeyInfo,  Is.EqualTo(dotnet.ExportSubjectPublicKeyInfo()), "a key on P-256 is named as before");
                Assert.That(old.Thumbprint,            Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(dotnet.ExportSubjectPublicKeyInfo()))));

                foreach (var algorithm in SigningKey.Supported)
                {

                    var key      = SigningKey.New(algorithm);
                    var again    = SigningKey.FromPEM(key.ToPEM());
                    var pem      = key.CertificationRequestPEM("CN=phone");
                    var request  = new Pkcs10CertificationRequest(Convert.FromBase64String(pem[PemEncoding.Find(pem).Base64Data].ToString()));

                    Assert.That(again.Algorithm,   Is.EqualTo(algorithm));
                    Assert.That(again.Thumbprint,  Is.EqualTo(key.Thumbprint), $"a key of {algorithm.Name} is read as it was kept");
                    Assert.That(request.GetCertificationRequestInfo().SubjectPublicKeyInfo.GetDerEncoded(), Is.EqualTo(key.SubjectPublicKeyInfo));
                    Assert.That(algorithm == SigningKey.Composite
                                    ? CompositeMLDsaX509.TryVerify(request, out _)
                                    : request.Verify(),
                                Is.True, $"the request of a key of {algorithm.Name} is signed by it");

                }

                Assert.That(SigningKey.FirstOf([ "ML-DSA-65", "ES256", "ML-DSA-44-Ed25519" ]),  Is.EqualTo(SigningKey.ES256), "the first the provider lists that the phone makes");
                Assert.That(SigningKey.FirstOf([ "ML-DSA-65" ]),                                Is.Null);
                Assert.That(() => SigningKey.FromPEM("-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----"), Throws.InstanceOf<FormatException>());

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
