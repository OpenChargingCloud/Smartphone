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

using System.Globalization;

using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.Smartphone.Provider
{

    /// <summary>
    /// Where the account of this phone stands at its e-mobility provider, as
    /// the provider said the last time it was asked (<c>GET /api/v1/tickets</c>,
    /// its "account"): let in, waiting to be let in, or suspended, a sentence
    /// for the driver where it is not let in, the most a charging ticket of
    /// the account may promise, and where its tickets have to say they may be
    /// used.
    /// </summary>
    /// <remarks>
    /// A provider that says nothing of the account is one from before
    /// accounts had a state: the account is let in, and its tickets are
    /// unlimited and good everywhere.
    /// </remarks>
    /// <param name="State">"active", "pending" or "suspended".</param>
    /// <param name="Reason">Why the operator suspended it, where it said.</param>
    /// <param name="Message">What the provider tells the driver of it, where it is not let in.</param>
    /// <param name="Limits">The most a ticket of the account may promise.</param>
    /// <param name="Conditions">Where a ticket of the account has to say it may be used.</param>
    /// <param name="ReceivedAt">When the phone was told.</param>
    public sealed record ProviderStanding(String               State,
                                          String?              Reason,
                                          String?              Message,
                                          AccountTicketLimits  Limits,
                                          TicketConditions     Conditions,
                                          DateTimeOffset       ReceivedAt)
    {

        #region Properties

        /// <summary>
        /// Whether the account is let in: it may ask for an account key, a
        /// ticket and a start.
        /// </summary>
        public Boolean IsActive
            => State == "active";

        /// <summary>
        /// Why the account may ask for nothing now, in the provider's words
        /// where it gave any - or null, where it may.
        /// </summary>
        public String? WhyNotActive

            => IsActive
                   ? null
                   : Message ?? (State == "pending"
                                     ? "The account waits to be let in by the operator of the e-mobility provider."
                                     : $"The account is {State}{(Reason is not null ? $": {Reason}" : "")}.");

        #endregion

        #region (static) Of(Tickets, Now)

        /// <summary>
        /// Where the account stands, as the provider's answer to
        /// <c>GET /api/v1/tickets</c> says.
        /// </summary>
        public static ProviderStanding Of(JObject?        Tickets,
                                          DateTimeOffset  Now)
        {

            if (Tickets?["account"] is not JObject account)
                return new ProviderStanding("active", null, null, AccountTicketLimits.None, TicketConditions.None, Now);

            return new ProviderStanding(account.Value<String>("state") is { Length: > 0 } state ? state : "active",
                                        account.Value<String>("reason"),
                                        account.Value<String>("message"),
                                        AccountTicketLimits.Parse(account["limits"]),
                                        TicketConditions.Parse(account["conditions"]),
                                        Now);

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// What the pages are told of it.
        /// </summary>
        public JObject ToJSON()

            => new (new JProperty("state",       State),
                    new JProperty("reason",      Reason),
                    new JProperty("message",     WhyNotActive),
                    new JProperty("limits",      Limits.ToJSON()),
                    new JProperty("conditions",  Conditions.ToJSON()),
                    new JProperty("receivedAt",  ReceivedAt.ToString("o")));

        #endregion

    }


    /// <summary>
    /// The most a charging ticket of an account may promise, as its
    /// e-mobility provider says: its own limits, or the provider's for
    /// everybody. A limit that is set has to be named in every ticket, and
    /// no higher.
    /// </summary>
    /// <param name="MaxKW">At most so much power, in kW.</param>
    /// <param name="MaxKWh">At most so much energy, in kWh.</param>
    /// <param name="MaxMinutes">At most so long, in minutes.</param>
    /// <param name="MaxValidityDays">Good for at most so many days.</param>
    /// <param name="MaxOpenTickets">At most so many tickets at once that are neither over nor taken back.</param>
    public sealed record AccountTicketLimits(Decimal?  MaxKW            = null,
                                             Decimal?  MaxKWh           = null,
                                             UInt32?   MaxMinutes       = null,
                                             UInt32?   MaxValidityDays  = null,
                                             UInt32?   MaxOpenTickets   = null)
    {

        /// <summary>
        /// No limits at all.
        /// </summary>
        public static readonly AccountTicketLimits None = new ();

        #region (static) Parse(JSON)

        /// <summary>
        /// The limits as the provider says them: what is not a number above
        /// 0 is no limit.
        /// </summary>
        public static AccountTicketLimits Parse(JToken? JSON)
        {

            if (JSON is not JObject json)
                return None;

            static Decimal? Number(JToken? Value)
                => Value is JToken { Type: JTokenType.Integer or JTokenType.Float } number && number.Value<Decimal>() is > 0 and var value ? value : null;

            static UInt32? Whole(JToken? Value)
                => Value is JToken { Type: JTokenType.Integer } number && number.Value<Int64>() is > 0 and <= UInt32.MaxValue and var value ? (UInt32) value : null;

            return new AccountTicketLimits(Number(json["maxKW"]),
                                           Number(json["maxKWh"]),
                                           Whole (json["maxMinutes"]),
                                           Whole (json["maxValidityDays"]),
                                           Whole (json["maxOpenTickets"]));

        }

        #endregion

        #region Within(Chosen, Validity, out Changed)

        /// <summary>
        /// The limits of a ticket, as the driver chose them, held to these: a
        /// limit of energy or time the driver did not choose, or chose higher,
        /// is the highest of the choices everybody has that is within it - or
        /// the provider's limit itself, where none is -, and a limit of the
        /// power is the provider's. What was changed is said, for the driver.
        /// </summary>
        /// <param name="Chosen">The limits the driver chose, or null.</param>
        /// <param name="Changed">What was held to the provider's limits, in words - or null, where nothing was.</param>
        public TicketLimits? Within(TicketLimits?  Chosen,
                                    out String?    Changed)
        {

            var kWh      = Chosen?.KWh;
            var minutes  = Chosen?.Minutes;
            var kW       = Chosen?.KW;
            var changes  = new List<String>();

            if (MaxKWh is Decimal maxKWh && (kWh is not Decimal chosenKWh || chosenKWh > maxKWh))
            {
                kWh = TicketLimits.EnergyChoices.Where(choice => choice <= maxKWh).DefaultIfEmpty(maxKWh).Max();
                changes.Add($"{kWh.Value.ToString("0.###", CultureInfo.InvariantCulture)} kWh");
            }

            if (MaxMinutes is UInt32 maxMinutes && (minutes is not UInt32 chosenMinutes || chosenMinutes > maxMinutes))
            {
                minutes = TicketLimits.TimeChoices.Where(choice => choice <= maxMinutes).DefaultIfEmpty(maxMinutes).Max();
                changes.Add(Charging.TransactionLimit.Duration(minutes.Value * 60m));
            }

            if (MaxKW is Decimal maxKW && (kW is not Decimal chosenKW || chosenKW > maxKW))
            {
                kW = maxKW;
                changes.Add($"{maxKW.ToString("0.###", CultureInfo.InvariantCulture)} kW");
            }

            Changed = changes.Count > 0 ? String.Join(", ", changes) : null;

            return kWh is null && minutes is null && kW is null
                       ? null
                       : new TicketLimits(kWh, minutes, kW);

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// The limits that are set, as the provider names them.
        /// </summary>
        public JObject ToJSON()
        {

            var json = new JObject();

            if (MaxKW           is Decimal kW)       json.Add(new JProperty("maxKW",            kW));
            if (MaxKWh          is Decimal kWh)      json.Add(new JProperty("maxKWh",           kWh));
            if (MaxMinutes      is UInt32  minutes)  json.Add(new JProperty("maxMinutes",       minutes));
            if (MaxValidityDays is UInt32  days)     json.Add(new JProperty("maxValidityDays",  days));
            if (MaxOpenTickets  is UInt32  open)     json.Add(new JProperty("maxOpenTickets",   open));

            return json;

        }

        #endregion

    }

}
