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

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.COSE;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

#endregion

namespace cloud.charging.open.Smartphone.Provider
{

    /// <summary>
    /// A key of this phone at its e-mobility provider - an account key or the
    /// key of a ticket - of one of the two signature algorithms of charging
    /// tickets (the paper "Charging Tickets", version 0.2, section 2.1): the
    /// composite of ML-DSA-44 and Ed25519 of RFC 10073, which a provider
    /// lists first, or ECDSA on P-256, which it lists while its drivers
    /// still have keys of it.
    /// </summary>
    /// <remarks>
    /// Kept as PKCS#8, of either algorithm: a composite as RFC 10073 writes
    /// it, its ML-DSA seed and Ed25519 key; a key on P-256 as RFC 5915 does.
    /// </remarks>
    public sealed class SigningKey
    {

        #region Data

        /// <summary>
        /// The composite of ML-DSA-44 and Ed25519, COSE algorithm -58.
        /// </summary>
        public static COSEAlgorithm  Composite  => COSEAlgorithm.MLDsa44Ed25519;

        /// <summary>
        /// ECDSA on P-256 with SHA-256, COSE algorithm -7.
        /// </summary>
        public static COSEAlgorithm  ES256      => COSEAlgorithm.ES256;

        /// <summary>
        /// The algorithms this phone makes keys of, the one it prefers first.
        /// </summary>
        public static IReadOnlyList<COSEAlgorithm> Supported { get; } = [ Composite, ES256 ];

        #endregion

        #region Properties

        /// <summary>
        /// Its signature algorithm.
        /// </summary>
        public COSEAlgorithm           Algorithm    { get; }

        /// <summary>
        /// Its private key, as Styx signs with it.
        /// </summary>
        public AsymmetricKeyParameter  PrivateKey   { get; }

        /// <summary>
        /// Its public key, as Styx checks with it.
        /// </summary>
        public AsymmetricKeyParameter  PublicKey    { get; }

        /// <summary>
        /// Whether it is the composite of ML-DSA-44 and Ed25519.
        /// </summary>
        public Boolean                 IsComposite
            => Algorithm == Composite;

        #endregion

        #region (private) Constructor(s)

        private SigningKey(COSEAlgorithm           Algorithm,
                           AsymmetricKeyParameter  PrivateKey,
                           AsymmetricKeyParameter  PublicKey)
        {
            this.Algorithm   = Algorithm;
            this.PrivateKey  = PrivateKey;
            this.PublicKey   = PublicKey;
        }

        #endregion


        #region (static) FirstOf(Listed)

        /// <summary>
        /// The first of the algorithms a provider lists that this phone makes
        /// keys of - or null, where it lists none of them.
        /// </summary>
        /// <param name="Listed">The algorithms a provider lists, by their names: "ML-DSA-44-Ed25519", "ES256".</param>
        public static COSEAlgorithm? FirstOf(IEnumerable<String> Listed)
        {

            foreach (var name in Listed)
                foreach (var algorithm in Supported)
                    if (algorithm.Name == name)
                        return algorithm;

            return null;

        }

        #endregion

        #region (static) New(Algorithm)

        /// <summary>
        /// A new key of the given algorithm.
        /// </summary>
        public static SigningKey New(COSEAlgorithm Algorithm)
        {

            if (Algorithm == Composite)
            {
                var key = CompositeMLDsaPrivateKeyParameters.Generate(CompositeMLDsaParameters.MLDsa44Ed25519);
                return new SigningKey(Composite, key, key.GetPublicKey());
            }

            if (Algorithm == ES256)
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                return FromPKCS8(key.ExportPkcs8PrivateKey());
            }

            throw new ArgumentException($"This phone makes no keys of {Algorithm.Name}.", nameof(Algorithm));

        }

        #endregion

        #region (static) FromPEM(PEM) / FromPKCS8(DER)

        /// <summary>
        /// A key as its PKCS#8 PEM keeps it.
        /// </summary>
        public static SigningKey FromPEM(String PEM)
        {

            var fields = PemEncoding.Find(PEM);

            if (PEM[fields.Label] is not "PRIVATE KEY")
                throw new FormatException($"A key is kept as a PRIVATE KEY, not as {PEM[fields.Label].ToString()}.");

            return FromPKCS8(Convert.FromBase64String(PEM[fields.Base64Data].ToString()));

        }

        /// <summary>
        /// A key from its PKCS#8 PrivateKeyInfo.
        /// </summary>
        public static SigningKey FromPKCS8(Byte[] DER)
        {
            try
            {
                return ParsePKCS8(DER);
            }
            catch (Exception e) when (e is not (FormatException or OutOfMemoryException))
            {
                throw new FormatException($"The key cannot be read: {e.Message}", e);
            }
        }

        private static SigningKey ParsePKCS8(Byte[] DER)
        {

            var info = PrivateKeyInfo.GetInstance(DER);

            if (CompositeMLDsaX509.TryGetComposite(info.PrivateKeyAlgorithm, out var composite))
            {

                if (composite != CompositeMLDsaParameters.MLDsa44Ed25519 ||
                   !CompositeMLDsaX509.TryParsePrivateKey(info, out var compositeKey))
                    throw new FormatException($"The key is of the composite {composite.Name}, which this phone does not sign with.");

                return new SigningKey(Composite, compositeKey, compositeKey.GetPublicKey());

            }

            if (PrivateKeyFactory.CreateKey(info) is not ECPrivateKeyParameters ec ||
                ec.PublicKeyParamSet?.Equals(SecObjectIdentifiers.SecP256r1) != true)
                throw new FormatException("The key is neither the composite of ML-DSA-44 and Ed25519 nor one on P-256.");

            var privateKey  = new ECPrivateKeyParameters("EC", ec.D, SecObjectIdentifiers.SecP256r1);
            var point       = privateKey.Parameters.G.Multiply(privateKey.D).Normalize();

            return new SigningKey(ES256, privateKey, new ECPublicKeyParameters("EC", point, SecObjectIdentifiers.SecP256r1));

        }

        #endregion

        #region ToPEM()

        /// <summary>
        /// The key as PKCS#8 PEM: how it is kept.
        /// </summary>
        public String ToPEM()

            => PemEncoding.WriteString("PRIVATE KEY",
                                       PrivateKey is CompositeMLDsaPrivateKeyParameters composite
                                           ? composite.ToPrivateKeyInfo().GetDerEncoded()
                                           : PrivateKeyInfoFactory.CreatePrivateKeyInfo(PrivateKey).GetDerEncoded());

        #endregion


        #region SubjectPublicKeyInfo / Thumbprint

        /// <summary>
        /// The DER of the SubjectPublicKeyInfo of its public key: for P-256 as
        /// RFC 5480 writes it, the curve by its name and the point uncompressed.
        /// </summary>
        public Byte[] SubjectPublicKeyInfo

            => SubjectPublicKeyInfoOf(PublicKey).GetDerEncoded();

        /// <summary>
        /// The SHA-256 of its SubjectPublicKeyInfo, as hex: how a ticket key is
        /// named where its whole is too long.
        /// </summary>
        public String Thumbprint

            => Convert.ToHexStringLower(SHA256.HashData(SubjectPublicKeyInfo));

        #endregion

        #region COSEKey

        /// <summary>
        /// Its public key as a ticket writes it (section 2.2): the composite as
        /// { 1: 7, 3: -58, -1: the 1344 bytes } - kty AKP, its alg, pub -, a key
        /// on P-256 as { 1: 2, -1: 1, -2: x, -3: y } - kty EC2, crv P-256.
        /// </summary>
        public CBORValue COSEKey
        {
            get
            {

                if (PublicKey is CompositeMLDsaPublicKeyParameters composite)
                    return CBORValue.FromMap([
                               new (CBORValue.FromInt64( 1), CBORValue.FromInt64(7)),                    // kty: AKP
                               new (CBORValue.FromInt64( 3), CBORValue.FromInt64(Composite.Value)),      // alg: -58
                               new (CBORValue.FromInt64(-1), CBORValue.FromBytes(composite.GetEncoded()))
                           ]);

                var point = ((ECPublicKeyParameters) PublicKey).Q;

                return CBORValue.FromMap([
                           new (CBORValue.FromInt64( 1), CBORValue.FromInt64(2)),                        // kty: EC2
                           new (CBORValue.FromInt64(-1), CBORValue.FromInt64(1)),                        // crv: P-256
                           new (CBORValue.FromInt64(-2), CBORValue.FromBytes(point.AffineXCoord.GetEncoded())),
                           new (CBORValue.FromInt64(-3), CBORValue.FromBytes(point.AffineYCoord.GetEncoded()))
                       ]);

            }
        }

        #endregion

        #region CertificationRequestPEM(Subject)

        /// <summary>
        /// A PKCS#10 request for a certificate of this key, signed by it - by
        /// both halves, for the composite: the proof that whoever asks holds it.
        /// </summary>
        /// <param name="Subject">Who asks, as an X.500 name: "CN=…".</param>
        public String CertificationRequestPEM(String Subject)
        {

            var request = PrivateKey is CompositeMLDsaPrivateKeyParameters composite
                              ? new Pkcs10CertificationRequest(new CompositeMLDsaX509.SignatureFactory(composite),
                                                               new X509Name(Subject),
                                                               composite.GetPublicKey().ToSubjectPublicKeyInfo(),
                                                               null)
                              : new Pkcs10CertificationRequest(new Asn1SignatureFactory("SHA256WITHECDSA", PrivateKey),
                                                               new X509Name(Subject),
                                                               SubjectPublicKeyInfoOf(PublicKey),
                                                               null);

            return PemEncoding.WriteString("CERTIFICATE REQUEST", request.GetDerEncoded());

        }

        #endregion

        #region IsKeyOf(Certificate)

        /// <summary>
        /// Whether the certificate is of this key.
        /// </summary>
        public Boolean IsKeyOf(X509Certificate2 Certificate)

            => TryPublicKeyOf(Certificate, out var algorithm, out var publicKey, out _) &&
               algorithm == Algorithm &&
               SubjectPublicKeyInfoOf(publicKey).GetDerEncoded().AsSpan().SequenceEqual(SubjectPublicKeyInfo);

        #endregion


        #region (static) TryPublicKeyOf(Certificate, out Algorithm, out PublicKey, out Error)

        /// <summary>
        /// The public key of a certificate - of the provider's ticket issuer, or
        /// of an account key -, where it is of an algorithm of charging tickets:
        /// what its signatures are checked with, and by which algorithm.
        /// </summary>
        public static Boolean TryPublicKeyOf(X509Certificate2                                 Certificate,
                                             [NotNullWhen(true)]  out COSEAlgorithm?          Algorithm,
                                             [NotNullWhen(true)]  out AsymmetricKeyParameter? PublicKey,
                                             [NotNullWhen(false)] out String?                 Error)
        {

            Algorithm  = null;
            PublicKey  = null;

            try
            {

                var info = new X509CertificateParser().ReadCertificate(Certificate.RawData).SubjectPublicKeyInfo;

                if (CompositeMLDsaX509.TryGetComposite(info.Algorithm, out var composite))
                {

                    if (composite != CompositeMLDsaParameters.MLDsa44Ed25519 ||
                       !CompositeMLDsaX509.TryParsePublicKey(info, out var compositeKey))
                    {
                        Error = $"The certificate '{Certificate.Subject}' is of the composite {composite.Name}, which this phone does not check.";
                        return false;
                    }

                    Algorithm  = Composite;
                    PublicKey  = compositeKey;
                    Error      = null;
                    return true;

                }

                if (PublicKeyFactory.CreateKey(info) is ECPublicKeyParameters ec &&
                    ec.PublicKeyParamSet?.Equals(SecObjectIdentifiers.SecP256r1) == true)
                {
                    Algorithm  = ES256;
                    PublicKey  = new ECPublicKeyParameters("EC", ec.Q, SecObjectIdentifiers.SecP256r1);
                    Error      = null;
                    return true;
                }

                Error = $"The certificate '{Certificate.Subject}' is neither of the composite of ML-DSA-44 and Ed25519 nor of a key on P-256.";
                return false;

            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Error = $"The certificate '{Certificate.Subject}' cannot be read: {e.Message}";
                return false;
            }

        }

        #endregion

        #region (private static) SubjectPublicKeyInfoOf(PublicKey)

        private static SubjectPublicKeyInfo SubjectPublicKeyInfoOf(AsymmetricKeyParameter PublicKey)

            => PublicKey is CompositeMLDsaPublicKeyParameters composite
                   ? composite.ToSubjectPublicKeyInfo()
                   : SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(PublicKey);

        #endregion


        public override String ToString()

            => $"{Algorithm.Name} key {Thumbprint[..16]}…";

    }

}
