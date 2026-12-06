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

#endregion

namespace cloud.charging.open.Smartphone.Provider
{

    /// <summary>
    /// The tickets a phone keeps for a station offline, as its e-mobility
    /// provider says them (<c>GET /api/v1/tickets</c>, its "offline"): the
    /// same for every app - the limits, the days, how many -, so that a
    /// ticket kept tells a charge point operator nothing of who keeps it
    /// (Charging Tickets 0.4, §5 and §10).
    /// </summary>
    /// <param name="Limits">What each ticket names: of energy or time at least, as a station offline starts no ticket without either.</param>
    /// <param name="ValidityDays">How many days a ticket is good for, from the start of the day in UTC it was asked on.</param>
    /// <param name="Count">How many such tickets an app holds at the most - or null, where the provider says no number.</param>
    public sealed record OfflineProfile(TicketLimits  Limits,
                                        UInt32        ValidityDays,
                                        UInt32?       Count)
    {

        #region Data

        /// <summary>
        /// The only "notBefore" there is: a ticket begins at the start of the
        /// day in UTC on which it is asked for.
        /// </summary>
        public const String StartOfDayUTC = "startOfDayUTC";

        /// <summary>
        /// How many tickets a phone keeps where its provider names no number.
        /// </summary>
        public const UInt32 DefaultCount = 3;

        #endregion

        #region Properties

        /// <summary>
        /// How many tickets this phone keeps.
        /// </summary>
        public UInt32 Keep
            => Count ?? DefaultCount;

        #endregion

        #region NotBefore(Now) / NotAfter(Now)

        /// <summary>
        /// When a ticket asked for now begins: the start of this day in UTC -
        /// not the second it was asked for, which would tell a charge point
        /// operator more than it needs.
        /// </summary>
        public static DateTimeOffset NotBefore(DateTimeOffset Now)

            => new (Now.UtcDateTime.Date, TimeSpan.Zero);

        /// <summary>
        /// When a ticket asked for now ends.
        /// </summary>
        public DateTimeOffset NotAfter(DateTimeOffset Now)

            => NotBefore(Now).AddDays(ValidityDays);

        #endregion

        #region (static) Parse(JSON)

        /// <summary>
        /// The profile as the provider says it - or null, where it says none,
        /// or one this phone cannot keep to: no limit of energy or time, no
        /// days, or a beginning other than the start of the day.
        /// </summary>
        public static OfflineProfile? Parse(JToken? JSON)
        {

            if (JSON is not JObject json)
                return null;

            var most    = AccountTicketLimits.Parse(json["limits"]);

            if (most.MaxKWh is null && most.MaxMinutes is null)
                return null;

            if (json["validityDays"] is not JToken { Type: JTokenType.Integer } days || days.Value<Int64>() is not (> 0 and <= 366))
                return null;

            if ((json.Value<String>("notBefore") ?? StartOfDayUTC) != StartOfDayUTC)
                return null;

            var count   = json["count"] is JToken { Type: JTokenType.Integer } number && number.Value<Int64>() is > 0 and <= 100
                              ? (UInt32) number.Value<Int64>()
                              : (UInt32?) null;

            return new OfflineProfile(new TicketLimits(most.MaxKWh, most.MaxMinutes, most.MaxKW),
                                      (UInt32) days.Value<Int64>(),
                                      count);

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// What the pages are told of it.
        /// </summary>
        public JObject ToJSON()

            => new (new JProperty("limits",        Limits.ToJSON()),
                    new JProperty("validityDays",  ValidityDays),
                    new JProperty("count",         Keep),
                    new JProperty("notBefore",     StartOfDayUTC));

        #endregion

    }

}
