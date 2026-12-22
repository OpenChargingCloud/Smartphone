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
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using COSEAlgorithm = org.GraphDefined.Vanaheimr.Illias.COSEAlgorithm;

using cloud.charging.open.protocols.WWCP.Node;

using cloud.charging.open.Smartphone.Charging;
using cloud.charging.open.Smartphone.Provider;

#endregion

namespace cloud.charging.open.Smartphone
{

    /// <summary>
    /// What came of asking the e-mobility provider: whether it worked, what to
    /// say about it - and whether only the phone's own files were at fault.
    /// </summary>
    public sealed record ProviderResult(Boolean  Success,
                                        String   Message,
                                        Boolean  NotSaved    = false,
                                        Boolean  Upstream    = false);


    public partial class Smartphone
    {

        #region Data

        /// <summary>
        /// The name of the directory beside the configuration file the account
        /// at the e-mobility provider and the tickets it issued are kept in.
        /// </summary>
        public const String  ProviderDirectoryName  = "provider";

        private readonly SemaphoreSlim     providerLock  = new (1, 1);
        private          ProviderAccount?  provider;

        /// <summary>
        /// The provider's client of the account, with its session.
        /// </summary>
        private          EMSPClient?       providerClient;

        /// <summary>
        /// Where the account stands at the provider, as it said last.
        /// </summary>
        private          ProviderStanding? providerStanding;

        /// <summary>
        /// How long after its ticket ran out the provider is still asked what
        /// became of a start: long enough for the operator's charge detail
        /// record, not for ever.
        /// </summary>
        public static readonly TimeSpan  ProviderReportWindow  = TimeSpan.FromDays(1);

        /// <summary>
        /// How long a page waits at most for what the provider says: an answer
        /// that takes longer is kept when it comes, and shown on the next ask.
        /// </summary>
        public static readonly TimeSpan  ProviderReportWait    = TimeSpan.FromSeconds(2);

        /// <summary>
        /// When the provider was last asked of each session, by its id.
        /// </summary>
        private readonly Dictionary<String, DateTimeOffset>  reportsAsked  = [];

        #endregion

        #region Properties

        /// <summary>
        /// Where the account at the e-mobility provider and its tickets are kept:
        /// a directory nobody but the account the phone runs under may read.
        /// </summary>
        public String            ProviderPath      { get; }

        /// <summary>
        /// The account of this phone at its e-mobility provider, if it has one.
        /// </summary>
        public ProviderAccount?  ProviderAccount
            => provider;

        /// <summary>
        /// Where the account stands at its e-mobility provider, as it said the
        /// last time it was asked - or null, where it was not asked yet.
        /// </summary>
        public ProviderStanding? ProviderStanding
            => providerStanding;

        /// <summary>
        /// How often the provider is asked at most what became of one session
        /// started through it: every 15 seconds, while its pages ask.
        /// </summary>
        public TimeSpan          ProviderReportInterval    { get; set; } = TimeSpan.FromSeconds(15);

        private String ProviderAccountFile
            => Path.Combine(ProviderPath, "account.json");

        private String ProviderTicketsPath
            => Path.Combine(ProviderPath, "tickets");

        #endregion


        #region (private) LoadProviderAccount()

        /// <summary>
        /// The account the phone had at the start - none where it had none, or
        /// where its file could not be read, which the log says.
        /// </summary>
        private ProviderAccount? LoadProviderAccount()
        {

            OwnerOnly.Directory(ProviderPath, problem => Log.Warning($"The account at the e-mobility provider is kept in '{ProviderPath}', which could not be closed to everybody else: {problem}", "provider"));

            if (!File.Exists(ProviderAccountFile))
                return null;

            try
            {

                if (ProviderAccount.TryParseStorage(JObject.Parse(File.ReadAllText(ProviderAccountFile)), out var account, out var error))
                    return account;

                Log.Warning(error, "provider");

            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warning($"The account at the e-mobility provider in '{ProviderAccountFile}' could not be read: {e.Message}", "provider");
            }

            return null;

        }

        #endregion


        #region SignUpAtProviderAsync(URL, Username, EMail, Who)

        /// <summary>
        /// Make an account at an e-mobility provider for this phone - with a
        /// password the phone makes up and keeps, which nobody has to type -
        /// and an account key of the phone, certified by the provider.
        /// </summary>
        /// <param name="URL">Where the provider is.</param>
        /// <param name="Username">The name of the account.</param>
        /// <param name="EMail">The e-mail address of the account.</param>
        /// <param name="Who">Who asked, for the log.</param>
        public async Task<ProviderResult> SignUpAtProviderAsync(String             URL,
                                                                String             Username,
                                                                String             EMail,
                                                                String             Who,
                                                                CancellationToken  CancellationToken  = default)
        {

            if (!IsProviderURL(URL, out var problem))
                return new ProviderResult(false, problem);

            if (String.IsNullOrWhiteSpace(Username) || String.IsNullOrWhiteSpace(EMail))
                return new ProviderResult(false, "An account at an e-mobility provider has a name and an e-mail address.");

            await providerLock.WaitAsync(CancellationToken);

            try
            {

                if (provider is not null)
                    return new ProviderResult(false, $"This phone has an account at {provider.URL} already, '{provider.Username}': forget it first.");

                // Made up and kept: the phone signs in with it, and nobody else
                // has to know it.
                var password  = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_');
                var client    = new EMSPClient(URL, DNSClient);
                var signedUp  = await client.SignUpAsync(Username.Trim(), EMail.Trim(), password, Username.Trim(), CancellationToken);

                if (!signedUp.Success)
                    return new ProviderResult(false, $"The e-mobility provider at {URL} made no account '{Username.Trim()}': {signedUp.Problem}", Upstream: signedUp.Status == 0);

                return await ConnectAsync(client, URL, Username.Trim(), EMail.Trim(), password, MadeUp: true, Who, CancellationToken);

            }
            finally
            {
                providerLock.Release();
            }

        }

        #endregion

        #region SignInAtProviderAsync(URL, Username, Password, Who, CancellationToken = default)

        /// <summary>
        /// Take an account the driver has at an e-mobility provider already -
        /// its name and password are kept by the phone from now on - and give
        /// it an account key of this phone.
        /// </summary>
        public async Task<ProviderResult> SignInAtProviderAsync(String             URL,
                                                                String             Username,
                                                                String             Password,
                                                                String             Who,
                                                                CancellationToken  CancellationToken  = default)
        {

            if (!IsProviderURL(URL, out var problem))
                return new ProviderResult(false, problem);

            if (String.IsNullOrWhiteSpace(Username) || String.IsNullOrEmpty(Password))
                return new ProviderResult(false, "Signing in at an e-mobility provider takes the name of the account and its password.");

            await providerLock.WaitAsync(CancellationToken);

            try
            {

                if (provider is not null)
                    return new ProviderResult(false, $"This phone has an account at {provider.URL} already, '{provider.Username}': forget it first.");

                return await ConnectAsync(new EMSPClient(URL, DNSClient, Username.Trim(), Password), URL, Username.Trim(), "", Password, MadeUp: false, Who, CancellationToken);

            }
            finally
            {
                providerLock.Release();
            }

        }

        #endregion

        #region (private) ConnectAsync(Client, URL, Username, EMail, Password, MadeUp, Who, CancellationToken)

        /// <summary>
        /// Signed in: the provider's name for itself and its ticket issuer, an
        /// account key of the phone certified by the provider, and all of it
        /// kept.
        /// </summary>
        private async Task<ProviderResult> ConnectAsync(EMSPClient         Client,
                                                        String             URL,
                                                        String             Username,
                                                        String             EMail,
                                                        String             Password,
                                                        Boolean            MadeUp,
                                                        String             Who,
                                                        CancellationToken  CancellationToken)
        {

            var tickets = await Client.TicketsAsync(CancellationToken);

            if (!tickets.Success)
                return new ProviderResult(false, $"The e-mobility provider at {URL} did not let '{Username}' in: {tickets.Problem}", Upstream: tickets.Status == 0);

            var party      = tickets.JSON?["party"]?.Value<String>();
            var issuerPEM  = tickets.JSON?["issuer"]?["pem"]?.Value<String>();

            if (String.IsNullOrEmpty(party) || String.IsNullOrEmpty(issuerPEM))
                return new ProviderResult(false, $"The e-mobility provider at {URL} says nothing of its charging tickets: no name of its own, or no ticket issuer. Is it one?", Upstream: true);

            if (!TryParseIssuerCertificate(issuerPEM, out var parsedIssuer, out var issuerProblem))
                return new ProviderResult(false, $"The e-mobility provider at {URL} sent a ticket issuer certificate that cannot be read: {issuerProblem}", Upstream: true);

            parsedIssuer.Dispose();

            var standing  = ProviderStanding.Of(tickets.JSON, TimeProvider.GetUtcNow());

            var account   = new ProviderAccount(URL.TrimEnd('/') + "/",
                                                Username,
                                                EMail,
                                                Password,
                                                party,
                                                issuerPEM,
                                                null,
                                                null,
                                                null,
                                                TimeProvider.GetUtcNow(),
                                                MadeUp);

            // Not let in yet: kept without an account key, which the provider
            // certifies none of until then - the phone asks for one as soon as
            // it is let in. Suspended: kept as well, the operator may let it in
            // again.
            if (!standing.IsActive)
            {

                if (!TryWriteOwnerOnly(ProviderAccountFile, account.ToStorageJSON(), out var notKept))
                    return new ProviderResult(false, $"The account at {URL} could not be written down: {notKept}", NotSaved: true);

                provider         = account;
                providerClient   = Client;
                providerStanding = standing;

                Log.Notice($"'{Who}' {(MadeUp ? "made" : "took")} the account '{Username}' at the e-mobility provider {party} at {URL}, which is {standing.State} there: {standing.WhyNotActive} " +
                           "It gets an account key of this phone once it is let in.",
                           "provider", "web");

                return new ProviderResult(true, $"This phone {(MadeUp ? "has" : "signs in with")} the account '{Username}' at {party} now, and cannot charge with it yet: {standing.WhyNotActive} " +
                                                "It asks for an account key as soon as the account is let in.");

            }

            var (certified, problem) = await CertifyAsync(Client, account, standing, CancellationToken);

            if (certified is null)
                return problem!;

            provider         = certified;
            providerClient   = Client;
            providerStanding = standing;

            Log.Notice($"'{Who}' {(MadeUp ? "made" : "took")} the account '{Username}' at the e-mobility provider {party} at {URL}; " +
                       $"this phone's account key is certified there ({certified.AccountCertificateId![..16]}…), and every start asks for a charging ticket of its own.",
                       "provider", "web");

            return new ProviderResult(true, MadeUp
                                                ? $"This phone has the account '{Username}' at {party} now, with a password of its own, and an account key the provider certified."
                                                : $"This phone signs in at {party} as '{Username}' now, with an account key the provider certified.");

        }

        #endregion

        #region (private) CertifyAsync(Client, Account, Standing, CancellationToken)

        /// <summary>
        /// An account key of this phone, made here and never anywhere else, and
        /// certified by the provider - kept with the account. Of the first
        /// algorithm the provider lists that the phone makes keys of: the
        /// composite of ML-DSA-44 and Ed25519 before P-256, and P-256 for a
        /// provider that lists none. The provider gets a signing request and
        /// takes nothing from it but the key, which the request proves the
        /// phone holds.
        /// </summary>
        private async Task<(ProviderAccount? Account, ProviderResult? Problem)> CertifyAsync(EMSPClient         Client,
                                                                                            ProviderAccount    Account,
                                                                                            ProviderStanding   Standing,
                                                                                            CancellationToken  CancellationToken)
        {

            var URL = Account.URL;

            if (Standing.KeyAlgorithm is not COSEAlgorithm algorithm)
                return (null, new ProviderResult(false, $"The e-mobility provider at {URL} certifies no account key of this phone: {Standing.WhyNoKey}", Upstream: true));

            var accountKey  = SigningKey.New(algorithm);
            var csr         = accountKey.CertificationRequestPEM("CN=" + Environment.MachineName);
            var certified   = await Client.AccountKeyAsync(csr, $"Smartphone {Environment.MachineName}", CancellationToken);

            if (!certified.Success)
                return (null, new ProviderResult(false, $"The e-mobility provider at {URL} certified no account key of this phone: {certified.Problem}", Upstream: certified.Status == 0));

            var certificatePEM  = certified.JSON?["certificate"]?.Value<String>();
            var certificateId   = certified.JSON?["accountCertificate"]?["id"]?.Value<String>();

            if (String.IsNullOrEmpty(certificatePEM) || String.IsNullOrEmpty(certificateId))
                return (null, new ProviderResult(false, $"The e-mobility provider at {URL} answered the account key with no certificate.", Upstream: true));

            try
            {

                using var certificate  = X509Certificate2.CreateFromPem(certificatePEM);

                if (!accountKey.IsKeyOf(certificate))
                    return (null, new ProviderResult(false, $"The e-mobility provider at {URL} certified another key than the one this phone asked for.", Upstream: true));

                if (!String.Equals(certificateId, Convert.ToHexString(SHA256.HashData(certificate.RawData)), StringComparison.OrdinalIgnoreCase))
                    return (null, new ProviderResult(false, $"The e-mobility provider at {URL} names the account certificate otherwise than by its SHA-256.", Upstream: true));

            }
            catch (CryptographicException e)
            {
                return (null, new ProviderResult(false, $"The e-mobility provider at {URL} sent a certificate that cannot be read: {e.Message}", Upstream: true));
            }

            var account = Account with {
                              AccountKeyPEM          = accountKey.ToPEM(),
                              AccountCertificatePEM  = certificatePEM,
                              AccountCertificateId   = certificateId.ToLowerInvariant()
                          };

            if (!TryWriteOwnerOnly(ProviderAccountFile, account.ToStorageJSON(), out var error))
            {

                // Not kept, and so of no use: taken back, so that no key of this
                // phone is certified that nobody has.
                await Client.RevokeAccountKeyAsync(certificateId, CancellationToken);

                return (null, new ProviderResult(false, $"The account at {URL} could not be written down: {error}", NotSaved: true));

            }

            return (account, null);

        }

        #endregion

        #region StandingAtProviderAsync(CancellationToken = default)

        /// <summary>
        /// Where the account stands at the provider now, as it says: let in or
        /// not, and the most a ticket of it may promise - and, once it was let
        /// in, an account key of this phone certified for it where it had none.
        /// Null with why, where the provider could not be asked.
        /// </summary>
        public async Task<(ProviderStanding? Standing, String? Error)> StandingAtProviderAsync(CancellationToken CancellationToken = default)
        {

            await providerLock.WaitAsync(CancellationToken);

            try
            {

                if (provider is not ProviderAccount account)
                    return (null, "This phone has no account at an e-mobility provider.");

                var client   = ClientOf(account);
                var tickets  = await client.TicketsAsync(CancellationToken);

                if (!tickets.Success)
                    return (null, $"{account.Party} did not say where the account '{account.Username}' stands: {tickets.Problem}");

                var standing = ProviderStanding.Of(tickets.JSON, TimeProvider.GetUtcNow());

                if (providerStanding?.State != standing.State)
                    Log.Info($"The account '{account.Username}' at {account.Party} is {standing.State}{(standing.WhyNotActive is String why ? $": {why}" : "")}.", "provider");

                providerStanding = standing;

                // A provider that put another ticket issuer first - of another
                // algorithm - signs with it from now on. Validate before
                // persisting so malformed PEM never corrupts account.json.
                if (standing.IssuerPEM is String issuerPEM && issuerPEM.ReplaceLineEndings("\n").Trim() != account.IssuerPEM.ReplaceLineEndings("\n").Trim())
                {

                    if (!TryParseIssuerCertificate(issuerPEM, out var issuer, out var issuerProblem))
                    {
                        var message = $"{account.Party} sent another ticket issuer certificate that cannot be read: {issuerProblem}";
                        Log.Warning(message, "provider");
                        return (standing, message);
                    }

                    using (issuer)
                    {

                        var renewed = account with { IssuerPEM = issuerPEM };

                        if (!TryWriteOwnerOnly(ProviderAccountFile, renewed.ToStorageJSON(), out var notKept))
                            return (standing, $"{account.Party} has another ticket issuer now, which could not be written down: {notKept}");

                        Log.Notice($"{account.Party} has another ticket issuer now: '{issuer.Subject}' ({Convert.ToHexStringLower(SHA256.HashData(issuer.RawData))[..16]}…).", "provider");

                        provider = account = renewed;

                    }

                }

                if (standing.IsActive && !account.IsCertified)
                {

                    var (certified, problem) = await CertifyAsync(client, account, standing, CancellationToken);

                    if (certified is null)
                        return (standing, problem!.Message);

                    provider = certified;

                    Log.Notice($"The account '{account.Username}' at {account.Party} was let in, and this phone's account key is certified there now ({certified.AccountCertificateId![..16]}…).",
                               "provider");

                }

                // A key of an algorithm the provider no longer accepts signs
                // nothing it takes: one of an algorithm it does is certified,
                // and the old one taken back.
                else if (standing.IsActive && account.IsCertified && account.AccountKey().Algorithm is var held && !standing.Accepts(held))
                {

                    var (certified, problem) = await CertifyAsync(client, account, standing, CancellationToken);

                    if (certified is null)
                        return (standing, $"{account.Party} no longer accepts the account key of this phone, of {held.Name}, and certified no new one: {problem!.Message}");

                    provider = certified;

                    var revoked = await client.RevokeAccountKeyAsync(account.AccountCertificateId, CancellationToken);

                    Log.Notice($"{account.Party} no longer accepts account keys of {held.Name}: this phone's account key is of {certified.AccountKey().Algorithm.Name} now ({certified.AccountCertificateId![..16]}…)" +
                               (revoked.Success ? ", and the old one is taken back." : $"; the old one could not be taken back: {revoked.Problem}"),
                               "provider");

                }

                return (standing, null);

            }
            finally
            {
                providerLock.Release();
            }

        }

        #endregion

        #region StandingFromProviderAsync(CancellationToken = default)

        /// <summary>
        /// Where the account stands at the provider, asked for a page: at most
        /// every <see cref="ProviderReportInterval"/>, and waited for no longer
        /// than <see cref="ProviderReportWait"/> - what comes later is kept, and
        /// shown on the next ask.
        /// </summary>
        public async Task StandingFromProviderAsync(CancellationToken CancellationToken = default)
        {

            if (provider is null || !IsReportDue("", TimeProvider.GetUtcNow()))
                return;

            var asking = StandingAtProviderAsync();

            ObserveInBackground(asking, "asking where the account stands at the e-mobility provider");

            try
            {
                await Task.WhenAny(asking, Task.Delay(ProviderReportWait, CancellationToken));
            }
            catch (OperationCanceledException)
            {
                // The page went away: what the provider says is kept all the same.
            }

        }

        #endregion

        #region ForgetProviderAsync(Who, CancellationToken = default)

        /// <summary>
        /// Forget the account at the e-mobility provider: its account key taken
        /// back there, where the provider can be reached, and its file deleted.
        /// The tickets the phone was issued stay, with the sessions they started.
        /// Not while a session started through the provider charges.
        /// </summary>
        public async Task<ProviderResult> ForgetProviderAsync(String             Who,
                                                              CancellationToken  CancellationToken  = default)
        {

            await providerLock.WaitAsync(CancellationToken);

            try
            {

                if (provider is not ProviderAccount account)
                    return new ProviderResult(false, "This phone has no account at an e-mobility provider.");

                // A session started through the provider is stopped through it,
                // which takes the account.
                if (Sessions.Active(TimeProvider.GetUtcNow()).FirstOrDefault(session => session.Start is not null) is ChargingSession charging)
                    return new ProviderResult(false, $"This phone is charging through {account.Party} at {charging.EVSEId} ({charging.Id}): stop the session first, as only the account can.");

                // An account that was never let in has no key to take back.
                var revoked = account.IsCertified
                                  ? await ClientOf(account).RevokeAccountKeyAsync(account.AccountCertificateId, CancellationToken)
                                  : new EMSPAnswer(true, 200, null, null);

                try
                {
                    File.Delete(ProviderAccountFile);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return new ProviderResult(false, $"The account could not be forgotten: '{ProviderAccountFile}' could not be deleted: {e.Message}", NotSaved: true);
                }

                provider          = null;
                providerClient    = null;
                providerStanding  = null;

                Log.Notice($"'{Who}' had this phone forget its account '{account.Username}' at {account.Party} ({account.URL})" +
                           (revoked.Success ? "; its account key is taken back there." : $"; its account key could not be taken back there: {revoked.Problem}"),
                           "provider", "web");

                return new ProviderResult(true, revoked.Success
                                                    ? $"This phone has forgotten its account at {account.Party}, and its account key is taken back there."
                                                    : $"This phone has forgotten its account at {account.Party}. Its account key could not be taken back there: {revoked.Problem}");

            }
            finally
            {
                providerLock.Release();
            }

        }

        #endregion

        #region ProviderJSON()

        /// <summary>
        /// The account at the e-mobility provider, as its page shows it.
        /// </summary>
        public JObject ProviderJSON()
        {

            var account   = provider;
            var standing  = account is not null ? providerStanding : null;

            return new JObject(
                       new JProperty("set",             account is not null),
                       new JProperty("account",         account?.ToJSON()),
                       new JProperty("standing",        standing?.ToJSON()),
                       new JProperty("offline",         OfflineJSON(standing)),
                       new JProperty("ticketValidity",  (Int32) ChargingTickets.Validity.TotalMinutes),
                       new JProperty("directory",       ProviderPath)
                   );

        }

        #endregion


        #region TicketForStartAsync(EVSEId, Limits = null, CancellationToken = default)

        /// <summary>
        /// A charging ticket for one start, from the e-mobility provider: a key
        /// made for it alone, the ticket good from now for an hour, signed by
        /// that key and the phone's account key - and back from the provider
        /// signed by its key and the provider's, the account's signature gone.
        /// Kept, with its key. With the limits the driver chose for this
        /// start, where any, held to those of the account at the provider:
        /// part of what both sign - as are the conditions the provider
        /// requires of the account's tickets, where it requires any. Asked for
        /// only where the provider lets the account in - which it is asked
        /// first -, and not for an EVSE its conditions rule out.
        /// </summary>
        public async Task<(IssuedTicket? Ticket, String? Error)> TicketForStartAsync(String             EVSEId,
                                                                                    TicketLimits?      Limits             = null,
                                                                                    CancellationToken  CancellationToken  = default)
        {

            if (provider is null)
                return (null, "This phone has no account at an e-mobility provider.");

            var (standing, notAsked) = await StandingAtProviderAsync(CancellationToken);

            if (provider is not ProviderAccount account)
                return (null, "This phone has no account at an e-mobility provider.");

            if (standing is null)
                return (null, notAsked);

            if (standing.WhyNotActive is String notActive)
                return (null, $"{account.Party} issues no charging ticket for {EVSEId}: {notActive}");

            if (!account.IsCertified)
                return (null, $"{account.Party} let the account in, and certified no account key of this phone: {notAsked}");

            var conditions = standing.Conditions;

            if (conditions.WhyNotWritable is String unwritable)
                return (null, $"{account.Party} issues no charging ticket for {EVSEId}: {unwritable}.");

            if (conditions.WhyNotAt(EVSEId) is String notHere)
                return (null, $"{account.Party} issues no charging ticket for {EVSEId}: {notHere}.");

            Limits = standing.Limits.Within(Limits, out var heldTo);

            if (heldTo is not null)
                Log.Info($"The charging ticket for {EVSEId} is held to {heldTo}: the most {account.Party} lets a ticket of the account '{account.Username}' promise.", "provider", "charging");

            // Of the first algorithm the provider lists: a key of another one
            // tells a charge point operator that its app is an old one.
            if (standing.KeyAlgorithm is not COSEAlgorithm algorithm)
                return (null, $"{account.Party} issues no charging ticket for {EVSEId}: {standing.WhyNoKey}");

            var now = DateTimeOffset.FromUnixTimeSeconds(TimeProvider.GetUtcNow().ToUnixTimeSeconds());

            return await IssueAsync(account, standing, algorithm, EVSEId, Limits, conditions, now, now + ChargingTickets.Validity, false, CancellationToken);

        }

        #endregion

        #region (private) IssueAsync(Account, Standing, Algorithm, EVSEId, Limits, Conditions, NotBefore, NotAfter, Offline, CancellationToken)

        /// <summary>
        /// A charging ticket from the e-mobility provider: a key made for it
        /// alone, the payload signed by that key and the phone's account key -
        /// and back from the provider signed by its key and the provider's,
        /// the account's signature gone. Kept, with its key.
        /// </summary>
        /// <param name="EVSEId">The EVSE it is asked for - empty for a ticket kept for a station offline.</param>
        /// <param name="Offline">Whether it is kept for a station offline.</param>
        private async Task<(IssuedTicket? Ticket, String? Error)> IssueAsync(ProviderAccount    Account,
                                                                             ProviderStanding   Standing,
                                                                             COSEAlgorithm      Algorithm,
                                                                             String             EVSEId,
                                                                             TicketLimits?      Limits,
                                                                             TicketConditions   Conditions,
                                                                             DateTimeOffset     NotBefore,
                                                                             DateTimeOffset     NotAfter,
                                                                             Boolean            Offline,
                                                                             CancellationToken  CancellationToken  = default)
        {

            var       what        = Offline ? "a station offline" : EVSEId;
            var       ticketKey   = SigningKey.New(Algorithm);
            var       accountKey  = Account.AccountKey();
            using var issuer      = Account.Issuer();

            var id        = RandomNumberGenerator.GetBytes(16);
            var payload   = ChargingTickets.Payload(id, Account.Party, ticketKey, NotBefore, NotAfter, Limits, Conditions, Standing.TicketVersion);
            var kid       = Convert.FromHexString(Account.AccountCertificateId!);
            var request   = ChargingTickets.Request(payload, ticketKey, accountKey, kid);

            var answer    = await ClientOf(Account).TicketAsync(request, CancellationToken);

            if (!answer.Success)
                return (null, $"{Account.Party} issued no charging ticket for {what}: {answer.Problem}");

            if (!TryBase64(answer.JSON?["ticket"], out var issued))
                return (null, $"{Account.Party} answered the ticket for {what} with no ticket.");

            if (!ChargingTickets.TryCheckIssued(issued, payload, ticketKey, issuer, kid, out var problem))
                return (null, problem);

            var ticket = new IssuedTicket(Convert.ToHexStringLower(id),
                                          Account.Party,
                                          NotBefore,
                                          NotAfter,
                                          issued,
                                          ticketKey.ToPEM(),
                                          ticketKey.Thumbprint,
                                          Convert.ToHexStringLower(SHA256.HashData(issuer.RawData)),
                                          EVSEId,
                                          TimeProvider.GetUtcNow(),
                                          Limits:   Limits,
                                          Offline:  Offline);

            // Its key signs what is done with the ticket from now on: lost, and
            // the ticket is nobody's.
            Directory.CreateDirectory(ProviderTicketsPath);

            if (!TryWriteOwnerOnly(TicketFile(ticket.Id), ticket.ToStorageJSON(), out var error))
                return (null, $"The charging ticket for {what} could not be kept, and with it its key: {error}");

            Log.Info($"{Account.Party} issued the charging ticket {ticket.Id} for {what}, good until {ticket.NotAfter:o}{(Limits is not null ? $" and limited to {Limits.InWords}" : "")}{(!Conditions.IsEmpty ? $", {Conditions.InWords}" : "")}: its key {ticket.KeyThumbprint[..16]}…, of {Algorithm.Name}, " +
                     "signed by the provider's ticket issuer and not by the account.",
                     "provider", "charging");

            return (ticket, null);

        }

        #endregion

        #region (private) RevokeUnusedTicketAsync(Ticket)

        /// <summary>
        /// A ticket nothing was started with, taken back at the provider: no
        /// start is made with it any more, and it no longer counts among the
        /// open tickets of the account, of which the provider may allow only
        /// so many. Where the provider cannot be asked, it runs out by itself.
        /// </summary>
        private async Task RevokeUnusedTicketAsync(IssuedTicket       Ticket,
                                                   CancellationToken  CancellationToken  = default)
        {

            if (provider is not ProviderAccount account || account.Party != Ticket.Party)
                return;

            var revoked = await ClientOf(account).RevokeTicketAsync(Ticket.Id, CancellationToken);

            if (revoked.Success)
                Log.Info($"The charging ticket {Ticket.Id}, with which nothing was started, is taken back at {account.Party}.", "provider", "charging");

            // 404 or 405: a provider that takes no ticket back - it runs out.
            else if (revoked.Status is not (404 or 405))
                Log.Warning($"The charging ticket {Ticket.Id}, with which nothing was started, could not be taken back at {account.Party}, and runs out at {Ticket.NotAfter:o}: {revoked.Problem}", "provider", "charging");

        }

        #endregion

        #region StartThroughProviderAsync(Ticket, EVSEId, EffectiveTree, TariffId, CancellationToken)

        /// <summary>
        /// Start charging through the e-mobility provider: a start request for
        /// this EVSE, now, signed by the ticket's key and sent with the ticket -
        /// and back countersigned by the provider's ticket issuer, with the
        /// token of this start alone and the authorization reference it sent the
        /// charge point operator. Kept with the ticket: it is what proves the
        /// driver asked for this start, and what the stop names.
        /// </summary>
        /// <param name="Ticket">The ticket of this start.</param>
        /// <param name="EVSEId">The EVSE, as the roaming network names it.</param>
        /// <param name="EffectiveTree">The digest of the version of the station's proof the phone checked, at a station of a roaming network.</param>
        /// <param name="TariffId">The tariff of that proof the price is of.</param>
        /// <param name="CancellationToken">To stop asking the provider.</param>
        public async Task<(ChargingStartReference? Start, String? Error)> StartThroughProviderAsync(IssuedTicket       Ticket,
                                                                                                   String             EVSEId,
                                                                                                   Byte[]?            EffectiveTree,
                                                                                                   String?            TariffId,
                                                                                                   CancellationToken  CancellationToken = default)
        {

            if (provider is not ProviderAccount account)
                return (null, "This phone has no account at an e-mobility provider.");

            var       ticketKey  = Ticket.TicketKey();
            using var issuer     = account.Issuer();

            var payload   = StartRequests.StartPayload(Ticket.Ticket, EVSEId, TimeProvider.GetUtcNow(), RandomNumberGenerator.GetBytes(16), EffectiveTree, TariffId);
            var request   = StartRequests.Sign(payload, StartRequests.StartContentType, ticketKey);
            var answer    = await ClientOf(account).StartAsync(Ticket.Id, Ticket.Ticket, request, CancellationToken);

            if (!answer.Success)
                return (null, $"{account.Party} started nothing at {EVSEId}: {answer.Problem}" +
                              (answer.Status is 404 or 405 ? " Does it take start requests yet?" : ""));

            if (!TryBase64(answer.JSON?["request"], out var countersigned))
                return (null, $"{account.Party} answered the start at {EVSEId} with no start request.");

            if (!StartRequests.TryCheckCountersigned(countersigned, request, ticketKey, issuer, TimeProvider.GetUtcNow(), null, out var countersignature, out var problem))
                return (null, problem);

            var start = new ChargingStartReference(countersignature.Token,
                                                   countersignature.AuthorizationReference,
                                                   Convert.ToHexStringLower(StartRequests.Digest(countersigned)),
                                                   countersignature.SignedAt);

            if (!TryWriteOwnerOnly(TicketFile(Ticket.Id), (Ticket with { Start = countersigned }).ToStorageJSON(), out var error))
            {

                // Started, and not kept: no stop could name it, so it is stopped
                // now, while the phone still has it.
                var (_, _, stopProblem) = await StopAtProviderAsync(account, Ticket, countersigned, countersignature, CancellationToken);

                return (null, $"{account.Party} started charging at {EVSEId}, and the start could not be kept with its ticket: {error} " +
                              (stopProblem is null ? "It was stopped again." : $"It could not be stopped again either: {stopProblem}"));

            }

            Log.Info($"{account.Party} countersigned the start at {EVSEId} with the charging ticket {Ticket.Id}: the token {start.Token}, the authorization reference {start.AuthorizationReference}.",
                     "provider", "charging");

            return (start, null);

        }

        #endregion

        #region StopThroughProviderAsync(Ticket, Start, CancellationToken)

        /// <summary>
        /// Stop a session that was started through the e-mobility provider: a
        /// stop request naming the ticket and the start, signed by the ticket's
        /// key, and back countersigned by the provider with the token and the
        /// reference of the start. Kept with the ticket.
        /// </summary>
        /// <param name="Ticket">The ticket the session was started with.</param>
        /// <param name="Start">What the session keeps of its start.</param>
        /// <param name="CancellationToken">To stop asking the provider.</param>
        public async Task<(ChargingStartReference? Stopped, String? Error)> StopThroughProviderAsync(ChargingTicketReference  Ticket,
                                                                                                    ChargingStartReference   Start,
                                                                                                    CancellationToken        CancellationToken = default)
        {

            if (provider is not ProviderAccount account)
                return (null, $"The session was started through {Ticket.Party}, and this phone has no account there any more to stop it with.");

            if (account.Party != Ticket.Party)
                return (null, $"The session was started through {Ticket.Party}, and this phone's account is at {account.Party}.");

            if (!TryReadTicket(Ticket.Id, out var issued, out var problem))
                return (null, problem);

            if (issued.Start is null || Convert.ToHexStringLower(StartRequests.Digest(issued.Start)) != Start.RequestDigest)
                return (null, $"The charging ticket {Ticket.Id} keeps no start, or another one than the session's: the session cannot be stopped with it.");

            var (stop, countersignature, stopProblem) = await StopAtProviderAsync(account,
                                                                                  issued,
                                                                                  issued.Start,
                                                                                  new ProviderCountersignature(Start.Token, Start.AuthorizationReference, Start.CountersignedAt),
                                                                                  CancellationToken);

            if (stop is null || countersignature is null)
                return (null, stopProblem);

            if (!TryWriteOwnerOnly(TicketFile(issued.Id), (issued with { Stop = stop }).ToStorageJSON(), out var error))
                Log.Warning($"{account.Party} countersigned the stop of {Start.Token}, and the stop could not be kept with the charging ticket {issued.Id}: {error}", "provider", "charging");

            return (Start with {
                        StopRequestDigest    = Convert.ToHexStringLower(StartRequests.Digest(stop)),
                        StopCountersignedAt  = countersignature.SignedAt
                    },
                    null);

        }

        #endregion

        #region ReportsFromProviderAsync(Sessions, CancellationToken)

        /// <summary>
        /// What the e-mobility provider says now of those of the given sessions
        /// that were started through it, kept with each: asked at most every
        /// <see cref="ProviderReportInterval"/> per session, and only while
        /// something of it is still to come - until the operator's charge
        /// detail record came or the start failed, and no longer than
        /// <see cref="ProviderReportWindow"/> after its ticket ran out. A
        /// provider that knows nothing of a start leaves it as it was. Waited
        /// for no longer than <see cref="ProviderReportWait"/>: a slow provider
        /// does not hold up the page, and what it says comes with the next.
        /// </summary>
        /// <param name="Sessions">The sessions a page is about to show.</param>
        /// <param name="CancellationToken">To stop waiting for the provider.</param>
        public async Task ReportsFromProviderAsync(IEnumerable<ChargingSession>  Sessions,
                                                   CancellationToken             CancellationToken = default)
        {

            if (provider is not ProviderAccount account)
                return;

            var now  = TimeProvider.GetUtcNow();
            var due  = Sessions.Where(session => session.Ticket is ChargingTicketReference ticket &&
                                                 session.Start  is not null                       &&
                                                 ticket.Party   == account.Party                  &&
                                                 now <= ticket.NotAfter + ProviderReportWindow    &&
                                                 session.Report?.IsFinal != true                  &&
                                                 IsReportDue(session.Id, now)).
                                ToArray();

            if (due.Length == 0)
                return;

            // Not cancelled with the page: an answer that comes late is still
            // kept, and any unexpected failure is observed and logged.
            var asking = Task.WhenAll(due.Select(session => ReportFromProviderAsync(account, session)));

            ObserveInBackground(asking, $"asking {account.Party} what became of its session(s)");

            try
            {
                await Task.WhenAny(asking, Task.Delay(ProviderReportWait, CancellationToken));
            }
            catch (OperationCanceledException)
            {
                // The page went away: what the provider says is kept all the same.
            }

        }

        /// <summary>
        /// Whether the provider may be asked of the given session now - of the
        /// account itself by the empty id - and if so, that it is being asked,
        /// so that nobody else asks at once.
        /// </summary>
        private Boolean IsReportDue(String Id, DateTimeOffset Now)
        {
            lock (reportsAsked)
            {

                if (reportsAsked.TryGetValue(Id, out var asked) && Now - asked < ProviderReportInterval)
                    return false;

                reportsAsked[Id] = Now;
                return true;

            }
        }

        /// <summary>
        /// What the provider says of one session, kept with it - and said in the
        /// log where it says something new. The live link of the session it
        /// passes on is followed from then on (<see cref="FollowPassedOnAsync"/>).
        /// </summary>
        private async Task ReportFromProviderAsync(ProviderAccount  Account,
                                                   ChargingSession  Session)
        {

            var answer = await ClientOf(Account).StartsOfTicketAsync(Session.Ticket!.Id);

            // 404 or 405: a provider that knows nothing of the start, or does not
            // tell yet - the session stays as it is, simulated where it was.
            if (!answer.Success || answer.JSON is null)
                return;

            var report = ProviderReport.Of(answer.JSON, Session.Start!, TimeProvider.GetUtcNow(), out var problem);

            if (problem is not null)
                Log.Warning($"{Account.Party} answered what became of the session {Session.Id} ({Session.Start!.Token}) with what does not fit it: {problem}", "provider", "charging");

            if (report is null)
                return;

            // Ended, and not by a stop of this phone: the ticket may have been
            // taken back, by the operator of the provider - which only the
            // provider's list of the account's tickets says.
            if (Session.Report?.RevokedAt is DateTimeOffset revokedBefore)
                report = report with { RevokedAt = revokedBefore, RevokedBy = Session.Report.RevokedBy };

            else if (report.State == "ended" && report.EndedAt is not null)
            {

                var tickets = await ClientOf(Account).TicketsAsync();

                if (tickets.Success &&
                    (tickets.JSON?["tickets"] as JArray ?? []).OfType<JObject>().
                        FirstOrDefault(ticket => String.Equals(ticket.Value<String>("id"), Session.Ticket.Id, StringComparison.OrdinalIgnoreCase)) is JObject issued &&
                    issued.Value<String>("status") == "revoked")
                {

                    report = report with {
                                 RevokedAt = DateTimeOffset.TryParse(issued.Value<String>("revokedAt"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var revokedAt)
                                                 ? revokedAt
                                                 : report.EndedAt,
                                 RevokedBy = issued.Value<String>("revokedBy")
                             };

                    Log.Warning($"{Account.Party} took the charging ticket {Session.Ticket.Id} of the session {Session.Id} back{(report.RevokedBy is String by ? $" - '{by}' did" : "")}: " +
                                $"its token {Session.Start!.Token} is blocked.", "provider", "charging");

                }

            }

            if (!Sessions.TryReport(Session.Id, report, out var reported, out var error))
            {
                Log.Warning($"{Account.Party} reported of the session {Session.Id} that {report.InWords}, and this phone could not keep it: {error}", "provider", "charging");
                return;
            }

            if (Session.Report?.InWords != report.InWords)
                Log.Info($"{Account.Party} reports of the session {Session.Id} ({Session.Start!.Token}) at {Session.EVSEId}: {report.InWords}.", "provider", "charging");

            await FollowPassedOnAsync($"{Account.Party}", reported);

        }

        #endregion

        #region (private) StopAtProviderAsync(Account, Ticket, Start, Of, CancellationToken)

        /// <summary>
        /// The stop request of a start, signed by the ticket's key, sent with the
        /// ticket and the start, and checked as it comes back countersigned.
        /// </summary>
        private async Task<(Byte[]? Stop, ProviderCountersignature? Countersignature, String? Error)> StopAtProviderAsync(ProviderAccount           Account,
                                                                                                                         IssuedTicket              Ticket,
                                                                                                                         Byte[]                    Start,
                                                                                                                         ProviderCountersignature  Of,
                                                                                                                         CancellationToken         CancellationToken  = default)
        {

            var       ticketKey  = Ticket.TicketKey();
            using var issuer     = Account.Issuer();

            var payload  = StartRequests.StopPayload(Ticket.Ticket, Start, TimeProvider.GetUtcNow(), RandomNumberGenerator.GetBytes(16));
            var request  = StartRequests.Sign(payload, StartRequests.StopContentType, ticketKey);
            var answer   = await ClientOf(Account).StopAsync(Ticket.Id, Ticket.Ticket, Start, request, CancellationToken);

            if (!answer.Success)
                return (null, null, $"{Account.Party} stopped nothing at {Ticket.EVSEId}: {answer.Problem}");

            if (!TryBase64(answer.JSON?["request"], out var countersigned))
                return (null, null, $"{Account.Party} answered the stop at {Ticket.EVSEId} with no stop request.");

            if (!StartRequests.TryCheckCountersigned(countersigned, request, ticketKey, issuer, TimeProvider.GetUtcNow(), Of, out var countersignature, out var problem))
                return (null, null, problem);

            Log.Info($"{Account.Party} countersigned the stop at {Ticket.EVSEId} of the token {Of.Token}.", "provider", "charging");

            return (countersigned, countersignature, null);

        }

        #endregion


        #region (private) TicketFile(Id) / TryReadTicket(Id, out Ticket, out Error)

        private String TicketFile(String Id)

            => Path.Combine(ProviderTicketsPath, Id + ".json");

        /// <summary>
        /// A ticket this phone was issued, as its file keeps it - by an id that
        /// is one, 16 bytes as hex, and so no path to anywhere else.
        /// </summary>
        private Boolean TryReadTicket(String                                  Id,
                                      [NotNullWhen(true)]  out IssuedTicket?  Ticket,
                                      [NotNullWhen(false)] out String?        Error)
        {

            Ticket = null;

            if (Id.Length != 32 || !Id.All(Uri.IsHexDigit))
            {
                Error = $"'{Id}' is no id of a charging ticket.";
                return false;
            }

            try
            {
                return IssuedTicket.TryParseStorage(JObject.Parse(File.ReadAllText(TicketFile(Id))), out Ticket, out Error);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                Error = $"The charging ticket {Id} could not be read, and with it its key: {e.Message}";
                return false;
            }

        }

        #endregion

        #region (private static) TryBase64(JSON, out Bytes)

        private static Boolean TryBase64(JToken? JSON, [NotNullWhen(true)] out Byte[]? Bytes)
        {

            Bytes = null;

            if (JSON?.Type != JTokenType.String)
                return false;

            try
            {
                Bytes = Convert.FromBase64String(JSON.Value<String>()!);
                return Bytes.Length > 0;
            }
            catch (FormatException)
            {
                return false;
            }

        }

        #endregion

        #region (private) ClientOf(Account)

        /// <summary>
        /// The client of the given account, with its session - made where there
        /// is none yet, e.g. after a start of the phone.
        /// </summary>
        private EMSPClient ClientOf(ProviderAccount Account)
        {

            var client = providerClient;

            if (client is null)
            {
                client = new EMSPClient(Account.URL, DNSClient, Account.Username, Account.Password);
                Interlocked.CompareExchange(ref providerClient, client, null);
                client = providerClient ?? client;
            }

            return client;

        }

        #endregion

        #region (private static) IsProviderURL(URL, out Problem)

        /// <summary>
        /// Whether the given text is a URL of an e-mobility provider: an https
        /// URL, or an http URL on this machine's loopback - credentials,
        /// sessions and the ticket issuer certificate are not sent in the clear
        /// over a network.
        /// </summary>
        private static Boolean IsProviderURL(String URL, out String Problem)
        {

            Problem = "";

            if (String.IsNullOrWhiteSpace(URL) || !Uri.TryCreate(URL.Trim(), UriKind.Absolute, out var uri) ||
                String.IsNullOrEmpty(uri.Host) ||
               (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            {
                Problem = $"'{URL}' is no https URL of an e-mobility provider (plain http is allowed on loopback only).";
                return false;
            }

            return true;

        }

        #endregion

        #region (private static) TryParseIssuerCertificate(PEM, out Certificate, out Error)

        /// <summary>
        /// Parse a provider's ticket issuer certificate from PEM and verify
        /// that its public key is of an algorithm this phone can check.
        /// </summary>
        private static Boolean TryParseIssuerCertificate(String                                      PEM,
                                                         [NotNullWhen(true)]  out X509Certificate2?  Certificate,
                                                         [NotNullWhen(false)] out String?            Error)
        {

            Certificate = null;

            try
            {

                var parsed = X509Certificate2.CreateFromPem(PEM);

                if (!SigningKey.TryPublicKeyOf(parsed, out _, out _, out var keyError))
                {
                    parsed.Dispose();
                    Error = keyError;
                    return false;
                }

                Certificate  = parsed;
                Error        = null;
                return true;

            }
            catch (Exception e) when (e is CryptographicException or ArgumentException or FormatException)
            {
                Error = e.Message;
                return false;
            }

        }

        #endregion

        #region (private) ObserveInBackground(Task, What)

        /// <summary>
        /// Observe an unexpected fault on a provider task that continues past
        /// <see cref="ProviderReportWait"/>, so it is logged rather than left
        /// unobserved.
        /// </summary>
        private void ObserveInBackground(Task Task, String What)
        {

            _ = Task.ContinueWith(
                    faulted => Log.Warning($"Unexpected error while {What}: {faulted.Exception!.GetBaseException().Message}", "provider"),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );

        }

        #endregion

        #region (private) TryWriteOwnerOnly(File, JSON, out Error)

        /// <summary>
        /// Write a file nobody but the account the phone runs under may read:
        /// next to it first, then moved over it, so that a half-written one is
        /// never what is there.
        /// </summary>
        private Boolean TryWriteOwnerOnly(String File, JObject JSON, out String Error)
        {

            Error = "";

            var temporary = File + ".new";

            try
            {
                System.IO.File.WriteAllText(temporary, JSON.ToString(Formatting.Indented));
                OwnerOnly.File(temporary, problem => Log.Warning($"'{File}' could not be closed to everybody else: {problem}", "provider"));
                System.IO.File.Move(temporary, File, overwrite: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Error = e.Message;
                try { System.IO.File.Delete(temporary); } catch (Exception) { }
                return false;
            }

        }

        #endregion

    }

}
