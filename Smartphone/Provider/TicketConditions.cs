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

using System.Text.RegularExpressions;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.MetrologicalCBOR;

#endregion

namespace cloud.charging.open.Smartphone.Provider
{

    /// <summary>
    /// Where a charge with a ticket may be made - the "conditions" of a
    /// charging ticket of version 2 (Charging Tickets, section 4): of one
    /// kind of current, in some countries, with some charge point operators,
    /// at some EVSEs. Each that is given has to hold, and of a list one entry.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A provider may require conditions of the tickets of an account, and
    /// says which with the account (<c>GET /api/v1/tickets</c>, its
    /// "account"). It adds none on its own - the ticket's key signs what the
    /// ticket says - and refuses a ticket that does not name them, or allows
    /// more than they do. So this phone writes them into every ticket as the
    /// provider said them, and nothing narrower: a ticket that says no more
    /// than the provider requires of many accounts tells its driver apart from
    /// none of them, where one held to a single EVSE of the driver's choosing
    /// would.
    /// </para>
    /// <para>
    /// A condition this phone does not know is not taken over - it could not
    /// write it - and the account is told to ask for no ticket: the provider
    /// would refuse every one.
    /// </para>
    /// </remarks>
    /// <param name="Current">"AC" or "DC": every connector of the EVSE of that current.</param>
    /// <param name="Countries">The countries of the location, ISO 3166-1 alpha-2.</param>
    /// <param name="CPOs">The charge point operators, as "DE*GEF".</param>
    /// <param name="EVSEs">The EVSEs, by their ids.</param>
    /// <param name="Unknown">The names of the conditions the provider requires that this phone does not know.</param>
    public sealed partial record TicketConditions(String?                 Current    = null,
                                                  IReadOnlyList<String>?  Countries  = null,
                                                  IReadOnlyList<String>?  CPOs       = null,
                                                  IReadOnlyList<String>?  EVSEs      = null,
                                                  IReadOnlyList<String>?  Unknown    = null)
    {

        #region Data

        /// <summary>No conditions at all: the ticket charges wherever its provider is taken.</summary>
        public static readonly TicketConditions None = new ();

        /// <summary>The most entries a list of a condition may have.</summary>
        public const Int32 MostEntries = 32;

        [GeneratedRegex(@"^[A-Z]{2}\*[A-Z0-9]{3}")]
        private static partial Regex CPOOfEVSE();

        #endregion

        #region Properties

        /// <summary>Whether no condition is given.</summary>
        public Boolean IsEmpty
            => Current is null && Countries is null && CPOs is null && EVSEs is null;

        /// <summary>
        /// Why no ticket can be written with these conditions - or null: the
        /// provider requires one this phone does not know.
        /// </summary>
        public String? WhyNotWritable

            => Unknown is { Count: > 0 }
                   ? $"the provider requires conditions of its tickets that this phone does not know: {String.Join(", ", Unknown)}"
                   : null;

        #endregion


        #region (static) Parse(JSON)

        /// <summary>
        /// The conditions the provider requires of the tickets of the account,
        /// as it says them: { "current", "countries", "cpos", "evses" }, each
        /// where it requires it. A list without entries, or that is no list of
        /// texts, is none; a name this phone does not know is kept as unknown.
        /// </summary>
        public static TicketConditions Parse(JToken? JSON)
        {

            if (JSON is not JObject json)
                return None;

            String?                 current    = null;
            IReadOnlyList<String>?  countries  = null;
            IReadOnlyList<String>?  cpos       = null;
            IReadOnlyList<String>?  evses      = null;
            var                     unknown    = new List<String>();

            static IReadOnlyList<String>? List(JToken Value)
                => Value is JArray array && array.Count is > 0 and <= MostEntries && array.All(entry => entry.Type == JTokenType.String && entry.Value<String>()!.Length > 0)
                       ? [.. array.Select(entry => entry.Value<String>()!).Distinct()]
                       : null;

            foreach (var (name, value) in json)
            {

                if (value is null || value.Type == JTokenType.Null)
                    continue;

                switch (name)
                {

                    case "current":
                        current = value.Type == JTokenType.String && value.Value<String>() is "AC" or "DC" ? value.Value<String>() : null;
                        if (current is null)
                            unknown.Add($"current {value}");
                        break;

                    case "countries":  countries  = List(value);  break;
                    case "cpos":       cpos       = List(value);  break;
                    case "evses":      evses      = List(value);  break;

                    default:
                        unknown.Add(name);
                        break;

                }

            }

            return new TicketConditions(current, countries, cpos, evses, unknown.Count > 0 ? unknown : null);

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// The conditions as the provider names them: only those given.
        /// </summary>
        public JObject ToJSON()
        {

            var json = new JObject();

            if (Current   is String current)  json.Add(new JProperty("current",   current));
            if (Countries is not null)        json.Add(new JProperty("countries", new JArray(Countries)));
            if (CPOs      is not null)        json.Add(new JProperty("cpos",      new JArray(CPOs)));
            if (EVSEs     is not null)        json.Add(new JProperty("evses",     new JArray(EVSEs)));
            if (Unknown   is { Count: > 0 })  json.Add(new JProperty("unknown",   new JArray(Unknown)));

            return json;

        }

        #endregion

        #region ToCBOR()

        /// <summary>
        /// The conditions as the CBOR map of a ticket: only those given, each
        /// list in the order the provider said it.
        /// </summary>
        public CBORValue ToCBOR()
        {

            static CBORValue Texts(IEnumerable<String> Entries)
                => CBORValue.FromArray([.. Entries.Select(CBORValue.FromText)]);

            var map = new List<KeyValuePair<CBORValue, CBORValue>>();

            if (Current   is String current)  map.Add(new (CBORValue.FromText("current"),   CBORValue.FromText(current)));
            if (Countries is not null)        map.Add(new (CBORValue.FromText("countries"), Texts(Countries)));
            if (CPOs      is not null)        map.Add(new (CBORValue.FromText("cpos"),      Texts(CPOs)));
            if (EVSEs     is not null)        map.Add(new (CBORValue.FromText("evses"),     Texts(EVSEs)));

            return CBORValue.FromMap(map);

        }

        #endregion

        #region WhyNotAt(EVSEId)

        /// <summary>
        /// Why a ticket with these conditions is no good at the given EVSE, as
        /// far as its id tells - or null: of its CPO and the EVSE itself. Its
        /// current and the country of its location the provider checks at the
        /// start, from what the CPO told it.
        /// </summary>
        /// <param name="EVSEId">The EVSE, as "DE*GEF*E2*1".</param>
        public String? WhyNotAt(String EVSEId)
        {

            if (EVSEs is not null && !EVSEs.Any(evse => Even(evse) == Even(EVSEId)))
                return $"its tickets charge at {String.Join(", ", EVSEs)} alone, and not at {EVSEId}";

            if (CPOs is not null && CPOOfEVSE().Match(EVSEId.ToUpperInvariant()) is { Success: true } cpo && !CPOs.Any(one => Even(one) == Even(cpo.Value)))
                return $"its tickets charge with {String.Join(", ", CPOs)} alone, and {EVSEId} is {cpo.Value}'s";

            return null;

        }

        #endregion

        #region InWords

        /// <summary>
        /// The conditions in words: "AC alone, in DE, AT, with DE*GEF".
        /// </summary>
        public String InWords

            => String.Join(", ", new[] {
                                     Current   is String current  ? $"{current} alone"                       : null,
                                     Countries is not null        ? $"in {String.Join(", ", Countries)}"     : null,
                                     CPOs      is not null        ? $"with {String.Join(", ", CPOs)}"        : null,
                                     EVSEs     is not null        ? $"at {String.Join(", ", EVSEs)}"         : null
                                 }.OfType<String>());

        #endregion

        #region (private static) Even(Id)

        /// <summary>An id as it is compared: without '*', '-' and blanks, upper case.</summary>
        private static String Even(String Id)
            => Id.Replace("*", "").Replace("-", "").Replace(" ", "").ToUpperInvariant();

        #endregion

    }

}
