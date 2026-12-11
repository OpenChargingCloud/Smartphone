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

namespace cloud.charging.open.Smartphone.Charging
{

    /// <summary>
    /// What a charging session started on a ticket shown to the station
    /// itself keeps of that start (Charging Tickets 0.4, §10): the station, as
    /// its signed challenge named it, the start request as it was sent, by its
    /// SHA-256, and whether the station proved itself by a root of its
    /// operator this phone holds - else its challenge is checked afterwards.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The station is offline: nobody reports the session to this phone while
    /// it charges. What it charged is what the station's meter signs and the
    /// station indicates while the phone is in reach - over BLE -, each value
    /// checked as one of a live link is; the rest its bill tells.
    /// </para>
    /// <para>
    /// The map may not know the station: then the session knows its EVSE by
    /// its id alone, and no price (<see cref="PriceKnown"/>) - its cost is
    /// what the bill says.
    /// </para>
    /// </remarks>
    /// <param name="Station">The station, by the id its challenge named.</param>
    /// <param name="Request">The SHA-256 of the start request as it was sent, hexadecimal, lower case.</param>
    /// <param name="Proven">Whether the station proved itself by a root of its operator this phone holds.</param>
    /// <param name="PriceKnown">Whether the map said what charging at its EVSE costs.</param>
    /// <param name="Certified">Whether the station's key came with its certificate: else it named itself by its "kid" alone, and its challenge's signature is not checked yet.</param>
    public sealed record StationStart(String   Station,
                                      String   Request,
                                      Boolean  Proven,
                                      Boolean  PriceKnown,
                                      Boolean  Certified  = true)
    {

        #region ToJSON() / TryParse(JSON)

        public JObject ToJSON()

            => new (new JProperty("station",     Station),
                    new JProperty("request",     Request),
                    new JProperty("proven",      Proven),
                    new JProperty("priceKnown",  PriceKnown),
                    new JProperty("certified",   Certified));

        public static StationStart? TryParse(JToken? JSON)

            => JSON is JObject json                                         &&
               json.Value<String>("station") is { Length: > 0 } station    &&
               json.Value<String>("request") is { Length: > 0 } request
                   ? new StationStart(station,
                                      request,
                                      json.Value<Boolean?>("proven")     ?? false,
                                      json.Value<Boolean?>("priceKnown") ?? false,
                                      json.Value<Boolean?>("certified")  ?? true)
                   : null;

        #endregion

    }

}
