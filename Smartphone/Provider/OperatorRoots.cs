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

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using Org.BouncyCastle.X509;

using BCX509Certificate = Org.BouncyCastle.X509.X509Certificate;

#endregion

namespace cloud.charging.open.Smartphone.Provider
{

    /// <summary>
    /// A root certificate of a CPO, as the e-mobility provider gives it: the
    /// certificate its stations' keys are certified up to (Charging Tickets
    /// 0.4, §10.2), believed until its "notAfter", and not after.
    /// </summary>
    /// <param name="CPO">The CPO, e.g. "DE*GEF".</param>
    /// <param name="KeyId">Its "kid": the SHA-256 of the certificate, hexadecimal, lower case.</param>
    /// <param name="NotAfter">Until when it is believed.</param>
    /// <param name="PEM">The certificate, in PEM.</param>
    /// <param name="Certificate">The certificate, read.</param>
    public sealed record OperatorRoot(String             CPO,
                                      String             KeyId,
                                      DateTimeOffset     NotAfter,
                                      String             PEM,
                                      BCX509Certificate  Certificate)
    {

        #region (static) TryParse(CPO, JSON, out Root, out Error)

        /// <summary>
        /// One root of the given CPO, as { "kid", "notAfter", "pem" } names it:
        /// a certificate in PEM whose SHA-256 is its "kid" - or why it is none.
        /// </summary>
        public static Boolean TryParse(String                                  CPO,
                                       JToken?                                 JSON,
                                       [NotNullWhen(true)]  out OperatorRoot?  Root,
                                       [NotNullWhen(false)] out String?        Error)
        {

            Root = null;

            if (JSON is not JObject json || json.Value<String>("pem") is not { Length: > 0 } pem)
            {
                Error = $"A root of {CPO} has no certificate in PEM.";
                return false;
            }

            Byte[] raw;
            DateTimeOffset certificateNotAfter;

            try
            {
                using var certificate = X509Certificate2.CreateFromPem(pem);
                raw                   = certificate.RawData;
                certificateNotAfter   = new DateTimeOffset(certificate.NotAfter.ToUniversalTime());
            }
            catch (CryptographicException e)
            {
                Error = $"A root of {CPO} is no certificate: {e.Message}";
                return false;
            }

            var kid = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();

            if (!String.Equals(json.Value<String>("kid"), kid, StringComparison.OrdinalIgnoreCase))
            {
                Error = $"A root of {CPO} names \"{json.Value<String>("kid")}\" as its \"kid\", and the SHA-256 of its certificate is {kid}.";
                return false;
            }

            var notAfter = certificateNotAfter;

            if (json.Value<String>("notAfter") is String given)
            {

                if (!DateTimeOffset.TryParse(given, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out notAfter))
                {
                    Error = $"The root {kid} of {CPO} has no time as its \"notAfter\": \"{given}\".";
                    return false;
                }

            }

            Root   = new OperatorRoot(CPO,
                                      kid,
                                      notAfter,
                                      pem,
                                      new X509CertificateParser().ReadCertificate(raw));
            Error  = null;
            return true;

        }

        #endregion

        #region ToJSON()

        public JObject ToJSON()

            => new (new JProperty("kid",       KeyId),
                    new JProperty("notAfter",  NotAfter.ToString("o")),
                    new JProperty("pem",       PEM));

        #endregion

    }


    /// <summary>
    /// The roots of the CPOs an e-mobility provider knows, as it gave them to
    /// this phone the last time it was asked (<c>GET /api/v1/tickets/operators</c>,
    /// Charging Tickets 0.4, §10.2 and §13): read with the tickets, and again
    /// with every status list. A station whose challenge's chain leads to one
    /// of the roots of its CPO is proven there and then, offline too; one of a
    /// CPO it has no root of is not proven - its challenge is checked
    /// afterwards, against the roots the provider gives then.
    /// </summary>
    /// <param name="EMSP">The provider that gave them.</param>
    /// <param name="ReadAt">When this phone read them.</param>
    /// <param name="Roots">The roots, those that did not hold left out.</param>
    public sealed record OperatorRoots(String                       EMSP,
                                       DateTimeOffset               ReadAt,
                                       IReadOnlyList<OperatorRoot>  Roots)
    {

        #region CPOs

        /// <summary>
        /// The CPOs it has roots of.
        /// </summary>
        public IReadOnlyList<String> CPOs

            => [ .. Roots.Select(root => root.CPO).Distinct(StringComparer.OrdinalIgnoreCase) ];

        #endregion

        #region For(EVSEId, Now)

        /// <summary>
        /// The roots, good now, of the CPO of the given EVSE - as ids are
        /// compared: without their stars, dashes and spaces, in upper case, the
        /// EVSE's id beginning with the CPO's. None, where it knows the CPO not,
        /// or none of its roots is good any more.
        /// </summary>
        public IReadOnlyList<BCX509Certificate> For(String          EVSEId,
                                                    DateTimeOffset  Now)

            => [ .. Roots.Where (root => root.NotAfter > Now && Even(EVSEId).StartsWith(Even(root.CPO), StringComparison.Ordinal)).
                          Select(root => root.Certificate) ];

        private static String Even(String Id)

            => new (Id.Where(character => character is not ('*' or '-' or ' ')).Select(Char.ToUpperInvariant).ToArray());

        #endregion


        #region (static) TryParse(EMSP, JSON, ReadAt, out Roots, out Skipped, out Error)

        /// <summary>
        /// The roots of CPOs as the given provider's answer names them:
        /// { "operators": [ { "cpo", "roots": [ { "kid", "notAfter", "pem" } ] } ] }.
        /// A root that does not hold is left out, and said why.
        /// </summary>
        /// <param name="EMSP">The provider that gave them.</param>
        /// <param name="JSON">Its answer.</param>
        /// <param name="ReadAt">When this phone read them.</param>
        /// <param name="Roots">The roots.</param>
        /// <param name="Skipped">Why roots were left out.</param>
        /// <param name="Error">Why the answer names no roots at all.</param>
        public static Boolean TryParse(String                                   EMSP,
                                       JToken?                                  JSON,
                                       DateTimeOffset                           ReadAt,
                                       [NotNullWhen(true)]  out OperatorRoots?  Roots,
                                       out IReadOnlyList<String>                Skipped,
                                       [NotNullWhen(false)] out String?         Error)
        {

            Roots    = null;
            Skipped  = [];

            if (JSON is not JObject json || json["operators"] is not JArray operators)
            {
                Error = $"{EMSP} named no \"operators\".";
                return false;
            }

            var roots    = new List<OperatorRoot>();
            var skipped  = new List<String>();

            foreach (var entry in operators)
            {

                if (entry is not JObject op || op.Value<String>("cpo") is not { Length: > 0 } cpo)
                {
                    skipped.Add($"{EMSP} named an operator without its \"cpo\".");
                    continue;
                }

                foreach (var root in op["roots"] as JArray ?? [])
                {
                    if (OperatorRoot.TryParse(cpo, root, out var read, out var notRead))
                        roots.Add(read);
                    else
                        skipped.Add(notRead);
                }

            }

            Roots    = new OperatorRoots(EMSP, ReadAt, roots);
            Skipped  = skipped;
            Error    = null;
            return true;

        }

        #endregion

        #region ToStorageJSON() / TryParseStorage(JSON, out Roots)

        /// <summary>
        /// As this phone keeps them: as the provider gave them, with who gave
        /// them and when they were read.
        /// </summary>
        public JObject ToStorageJSON()

            => new (new JProperty("emsp",       EMSP),
                    new JProperty("readAt",     ReadAt.ToString("o")),
                    new JProperty("operators",  new JArray(
                        Roots.GroupBy(root => root.CPO, StringComparer.OrdinalIgnoreCase).
                              Select (cpo  => new JObject(
                                                  new JProperty("cpo",    cpo.Key),
                                                  new JProperty("roots",  new JArray(cpo.Select(root => root.ToJSON())))
                                              ))
                    )));

        /// <summary>
        /// As this phone kept them, or null.
        /// </summary>
        public static OperatorRoots? TryParseStorage(JObject JSON)

            => JSON.Value<String>("emsp") is { Length: > 0 } emsp &&
               DateTimeOffset.TryParse(JSON.Value<String>("readAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var readAt) &&
               TryParse(emsp, JSON, readAt, out var roots, out _, out _)
                   ? roots
                   : null;

        #endregion

        #region ToJSON(Now)

        /// <summary>
        /// What the provider's page shows of them: when they were read, and
        /// how many roots of which CPOs are good now.
        /// </summary>
        public JObject ToJSON(DateTimeOffset Now)

            => new (new JProperty("readAt",     ReadAt.ToString("o")),
                    new JProperty("operators",  new JArray(
                        Roots.Where  (root => root.NotAfter > Now).
                              GroupBy(root => root.CPO, StringComparer.OrdinalIgnoreCase).
                              Select (cpo  => new JObject(
                                                  new JProperty("cpo",    cpo.Key),
                                                  new JProperty("roots",  cpo.Count())
                                              ))
                    )));

        #endregion

    }

}
