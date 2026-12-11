# Charging with a ticket shown at the station (draft)

How an EV driver with a contract at an **e-mobility provider (EMP, EMSP)**
charges with a **charging ticket** the app fetched from the EMP beforehand and
shows to the station itself - over **NFC** or **Bluetooth Low Energy (BLE)** -
so that the station starts on the ticket, without the EMP in between at the
start, and where it has to, without being online.

It is the same ticket as for charging
[through the EMP](ChargingThroughTheEMP.md): one per start, with a key of its
own made on the phone, signed by the EMP - the CPO learns which EMP pays, and
not who charges. What differs is the way to the station: not app → EMP → OCPI
→ CPO → station, but app → station. That takes away what the EMP adds today at
the start - its countersignature, its token, its real-time "yes" - and asks
the station to decide on what the ticket says alone.

What the EMP gives for it, what a station holds and checks, and the bytes that
go between app and station are said by the paper
[Charging Tickets](https://github.com/OpenChargingTechnology/Whitepapers/blob/master/ChargingTickets/README.md),
**version 0.4, §5 and §10**, which grew out of this draft. This document is the
app's side of it: what the app does, and what it has built of it.

**Status: a draft, partly built.** The app keeps tickets for a station offline
as the EMP's offline profile says, deletes those the EMP's signed status list
says were taken back, and starts and stops a charge at a station with requests
of version 2 - against a station it talks to through an interface
(`ITicketStation`), which its tests stand in for. A charge the station started
is a session on the app's pages, with the meter's signed values the station
indicates. Not built: NFC and BLE themselves (the app is a node that stands in
for the apps), and checking a station's challenge afterwards. Steps are marked by who does them - **[App]**, **[EMP]**,
**[Station]**, **[CSMS]** -, and what is not settled is marked **Open** and
collected under [Gaps and open points](#gaps-and-open-points).


## Who is offline

| | The phone | The station | Who decides on the ticket |
|---|---|---|---|
| **1** | offline | reaches its CSMS | the CSMS, asking the EMP in real time - **Open**, the paper's §13 |
| **2** | online, or not | does not reach its CSMS | the station alone |
| **3** | offline | does not reach its CSMS | the station alone |

Cases 2 and 3 are this document. A phone that is offline can not get a ticket
at the station, nor the roots of operators: it keeps tickets fetched
beforehand, and the roots of the CPOs its EMP knows, and checks a station
afterwards where it could not prove it then.


## The parties and their keys

| Who | Key | What it is trusted for |
|---|---|---|
| **The driver's account at the EMP** | an **account key**, made on the phone, of the first algorithm the EMP lists - the composite of ML-DSA-44 and Ed25519 by default | "this is me" - to the EMP alone, which certified it |
| **One ticket** | a **ticket key**, made on the phone for one ticket, of the same algorithm | "I hold this ticket" - to the station, as the ticket names the key and the EMP signed the ticket |
| **The EMP** | its **ticket issuers**, one of each algorithm it lists | "this EMP issued this ticket", and its status list - to the station, which holds them beforehand from its CSMS |
| **The station** | a **station key**, on P-256, certified by its operator up to the operator's root | "I am this station, with these EVSEs" - to the app, before it hands over a ticket |
| **The station's energy meter** | its signing key, attested in the station's proof | the signed meter values (OCMF) - nothing else |

The account key never reaches the station. The ticket key never leaves the
phone. The meter's key signs measurements and nothing else: it is no key for
the station to prove itself with.


## How it differs from charging through the EMP

| | Through the EMP | A ticket shown at the station |
|---|---|---|
| the ticket | fetched right before the start, good for an hour | fetched beforehand, good for the days of the offline profile, beginning at the start of the day in UTC |
| its limits | as the driver chose them | the profile's - of energy or time at least, the same for every app |
| the way to the station | app → EMP → OCPI `START_SESSION` → CSMS → station | app → station, over NFC or BLE |
| the start request | version 1, signed by the ticket key and countersigned by the EMP | version 2, signed by the ticket key alone, naming the station's challenge |
| the token | made by the EMP for this start | the ticket's id, 32 hexadecimal characters in lower case |
| who says yes | the EMP, in real time | the station, by the ticket and the status list it holds |
| a ticket taken back | refused by the EMP at once | refused by a station once it holds a list that says so; deleted by the app once it reads one |
| which station | the EVSE the driver picked; the EMP names it to the CPO | the station proves itself with a challenge its key signs |
| stopping | a stop request, countersigned by the EMP | a stop request of version 2, with a new challenge; or unplugging |


## Step 0 - Once: an account at the EMP

As for charging through the EMP:
[an account at the EMP](ChargingThroughTheEMP.md#step-1---once-an-account-at-the-emp),
with an account key certified from a PKCS#10 request.


## Step 1 - [App ↔ EMP] Tickets, beforehand

**[EMP]** names its **offline profile** in `GET /api/v1/tickets` (the paper's
§5), or `null`:

```
"offline": { "limits": { "maxKWh": 20 }, "validityDays": 7, "count": 3, "notBefore": "startOfDayUTC" }
```

**[App]** keeps that many tickets - `POST /api/v1/provider/offline-tickets` on
its own API, and the button *Keep tickets* on the provider's page
(`Smartphone.KeepOfflineTicketsAsync`):

1. It asks the EMP where the account stands, and takes nothing where the EMP
   names no profile, a profile without a limit of energy or time, or a
   beginning other than the start of the day.
2. It reads the **roots of the EMP's CPOs** (`GET /api/v1/tickets/operators`,
   the paper's §10.2 and §13, with the account: what the list tells is with
   whom the EMP peers) - `{"operators": [{"cpo", "roots": [{"kid", "notAfter",
   "pem"}]}]}`, one root certificate in PEM each, its `kid` the SHA-256 of
   the certificate. A root whose `kid` is not its certificate's is left out;
   each is believed until its `notAfter`, and not after. It keeps them
   (`OperatorRoots`, `operators.json` beside the account), and reads them
   again with every status list; an EMP that gives none leaves those read
   before. With them it checks the stations it could not prove
   ([Step 7](#step-7---app-afterwards)).
3. It reads the EMP's ticket issuers (`GET /api/v1/tickets/issuers`) and its
   status list (`GET /api/v1/tickets/status`, a COSE_Sign) - checked with the
   shared code of WWCP_Core (`TicketStatusList.TryVerify`): signed by one of
   those issuers, of this EMP, not over. A ticket it keeps that is on the list
   was taken back - on another device of the account, by the driver, by the
   EMP's operator - and is deleted with its key. A list that does not hold
   deletes nothing.
4. It deletes the tickets that are over without having been shown.
5. It asks for as many as are missing: each with a key of its own, of the
   first algorithm the EMP lists; `nbf` the start of this day in UTC, `exp`
   that and the profile's days; the profile's limits; the conditions the EMP
   requires of the account. Signed by the ticket key and the account key, as
   every ticket; kept with its key, marked `offline`.

Where the EMP holds the account to as many open tickets as the profile says,
the app keeps one fewer: a start through the EMP still gets a ticket.

**Nothing that tells drivers apart:** every ticket of the profile has the same
limits and the same days as every other app's, and begins at the start of a
day - not the second it was asked for.


## Step 2 - [App ↔ Station] Which station

The app has to know which station it talks to before it hands over a ticket:
a start request names one EVSE, and whoever gets it started there charges at
the driver's cost.

1. **[App]** sends a nonce, 16 random bytes.
2. **[Station]** answers with its **challenge** (the paper's §10.5): a
   COSE_Sign1 of its station key, the key's certificate up to its operator's
   root in the protected `x5chain`, over
   `{"typ": "StationChallenge", "v": 1, "station", "evses", "at", "nonce", "challenge"}` -
   the app's nonce, and 16 random bytes of its own, good once and for a
   minute.
3. **[App]** checks (`StationChallenge.TryRead`): signed by the key of the
   first certificate of the chain, with its algorithm; the app's nonce; the
   EVSE the driver picked among the station's. It proves the station by the
   roots of the CPO of that EVSE it holds, as the EMP gave them (the paper's
   §13; `OperatorRoots.For`, the EVSE's id beginning with the CPO's). Where it
   holds roots of that CPO, the chain has to lead to one of them - the station
   is then **proven**, there and then, offline too; one that leads to none is
   none of that CPO's, and is shown no ticket. Where it holds none of that
   CPO - one the EMP does not know, roots not read yet, or none good any more
   -, it goes on **not proven**, and keeps the challenge with the ticket, to
   be checked afterwards. The start does not rest on the root (§10.8, step 7):
   a start request is good at the station whose challenge it carries alone,
   for an EVSE that challenge names. What the root proves is where the driver
   charged, and that the ticket went to the CPO and to nobody else.

   A station whose key has no certificate yet signs without `x5chain`,
   naming its key by its `kid`, the SHA-256 of its SubjectPublicKeyInfo, in
   the unprotected header. The app does not know that key: it reads the
   payload - the nonce, the EVSE - and goes on, the station **not proven**
   whatever roots it holds, and the signature of its challenge not checked
   yet; it keeps the challenge with the ticket, to be checked once the key is
   known (`StationChallenge.Certified`, `StationStart.Certified`). A challenge
   that names its key neither way is none.

A relay that passes NFC or BLE on to another station of the same operator
could still fool the app; only measuring the distance would not be fooled.


## Step 3 - [App → Station] The ticket and the start request

**[App]** takes the ticket kept that ends first, good now and not ruled out at
that EVSE by its conditions, and writes a **start request of version 2** (the
paper's §10.6):

```
{
  "typ":       "StartRequest",
  "v":         2,
  "ticket":    h'SHA-256 of the ticket, as the EMP issued it',
  "evse":      "DE*GEF*E2*1",
  "at":        1798765200,
  "nonce":     h'16 random bytes',
  "challenge": h'the 16 bytes of the station'
}
```

signed by the ticket key alone. It keeps the ticket as **shown** - with the
request and the station's challenge - before it sends it: a ticket is shown
once, whatever comes of it. Then it sends one CBOR map,
`{"ticket": h'…', "start": h'…'}` (`StationTransfer.Map`), and reads the
station's answer, `{"started": true}` or `{"started": false, "reason": "…"}`
(`StationAnswer`) - the reason one of `NoStatusList`, `UnknownIssuer`,
`BadSignature`, `NotValidNow`, `Revoked`, `AlreadyUsed`, `NoLimits`,
`ConditionNotMet`, `BadStartRequest`, `BadChallenge` or `Unknown`, which the
app tells the driver in words. A station that gives no answer leaves the
ticket shown: whether it started, its meter's signed start value tells, or the
bill.

How the bytes travel (the paper's §10.7):

- **NFC:** the phone is a card (host card emulation) of the application
  `F0 4F 43 43 54 4B 54`; the station is the reader. SELECT (`00 A4 04 00`) -
  the app answers `{"v": 1, "nonce": h'16 bytes'}` and `90 00`; CHALLENGE
  (`80 10 00 00`) - the station's challenge, in chained commands; GET TICKET
  (`80 20 00 00`) - the map, in response chaining (`61 xx`, GET RESPONSE
  `00 C0 00 00`); RESULT (`80 30 00 00`) - the station's answer. Some 9.3 KB of
  a composite ticket and request, half a second to a second and a half.
- **BLE:** the station's GATT service `b4d73cff-3858-4207-a70d-9f49affd77e7`;
  the app writes its nonce to `5165c869-…` and gets the challenge indicated,
  writes the map to `e9264bd6-…` and gets the answer indicated on
  `e22ed1ab-…`. The map goes in writes with response of the MTU less three
  bytes, the first beginning with its length, four bytes, big-endian
  (`BLEFrames`). On iOS, which lets an app emulate a card in a few countries
  alone, BLE is the way.

Both are for the apps to build; this node has the identifiers
(`TicketStationIds`) and the framing, and talks to a station through
`ITicketStation`.


## Step 4 - [Station] Checks, and the start

The station checks as the paper's §10.8 says - the challenge, the status list,
the id, the limits first, the signatures last -, holds a ticket that promises
more than its operator takes of that EMP to the lower limit, and starts the
transaction with the ticket's id as its idToken (under OCPP 1.6 its first 20
hexadecimal characters). It keeps the ticket and the start request with the
transaction, and reports them once it is online again (§10.9, §10.11).

The tests of this app have a station that checks so (`TestStation`): with the
EMP's issuers and status list as its CSMS would give them, its station key
certified by an operator's root.


## Step 5 - [App] While it charges

The station's answer `{"started": true}` is a **charging session** on the
app's pages (`Smartphone.StartAtStationAsync`, its result's `Session`): of the
ticket, the station its challenge named, the start request by its SHA-256, and
whether the station proved itself by a root of its operator. It is at its EVSE
as the map knows it, of its price - at a station of a roaming network with the
evidence of its station, where its proof was checked and holds. A station the
map does not know is known by its EVSE id alone, and its price is **not
known**: its bill says it. It charges from the answer on; nothing is simulated.

Over BLE the station indicates its meter's **signed values** on the Result
characteristic while it charges, each one CBOR map, framed as its answer is:

    {"meter": "OCMF|{payload}|{signature}"}

\- the signed document as the meter wrote it, the same a live link brings
(`StationMeterValue`, `ITicketStation.MeterValuesAsync`). The app keeps each
with the session and checks it as it comes, as ad hoc at the CPO
([Step 4 there](AdHocChargingAtTheCPO.md#step-4---checking-every-signed-meter-value-as-it-comes))
(`Smartphone.FollowStationAsync`): with the key the proof of the station gives
for its meter, where the app checked its proof - else it keeps it unchecked -,
against the values before it, and to name the **ticket's id** as its
identification (`"ID"`), the idToken the station started with - under OCPP 1.6
its first 20 characters, the idTag. What it charged is what they say; it is
over once the meter signs the end of the transaction. A wrong value before the
end stops the session, and the charge at the station while the phone is in
reach; a wrong end value stops nothing - its bill is disputed at the EMP.
The station falling silent ends nothing at once: the driver walked away, and
it charges on. Where the app heard nothing of it for 24 hours
(`ChargingSession.StationSilence`) - no signed value since its start or the
last one -, it takes the session as finished (`ChargingSession.SilentSince`,
`"silentSince"` of the session's `"station"`): no longer active at its EVSE,
what it charged its bill says. A signed value that comes later makes it
charge again. Over NFC nothing comes while it charges.

**Proposed for the paper:** §10.7 says the Result characteristic carries
"meter values while charging", and not how. The map above is the app's
proposal.

A session the station started is **stopped at the station alone**: the app's
pages do not stop it, nor dispute it through a link. Where the station starts
another charge at its EVSE - the app never learned the end of the one before,
out of reach -, that one is over, stopped by the station.


## Step 6 - Stopping

- **By the driver:** a **stop request of version 2** - the ticket, `"start"`
  the SHA-256 of the start request of version 2 as it was sent, `at`, a nonce,
  and a new challenge of the station -, signed by the ticket key alone
  (`Smartphone.StopAtStationAsync`), sent as `{"ticket": h'…', "stop": h'…'}`.
  The station answers `{"stopped": true}` or `{"stopped": false, "reason": "…"}`;
  `NotCharging` - the charge was over already - is stopped all the same, not
  refused. Either way the session is over; what it charged, the meter's
  signed end value says.
- **By unplugging,** the limit, the vehicle or the station: the station ends
  the transaction, and the meter signs the end.


## Step 7 - [App] Afterwards

Once the station is online again, the CPO sends the CDR to the EMP, its token
the ticket's id; the EMP bills the account.

Once the app is online again and reads the roots of the EMP's CPOs - with the
tickets, with every status list -, it **checks the challenges it kept** of the
stations it could not prove (the paper's §10.5 and §13;
`Smartphone.CheckStationsAfterwards`, `StationChallenge.TryProve`): against the
roots of the CPO of the session's EVSE, the certificates as they were when it
read the challenge. A chain that leads to one of them is proven now
(`StationStart.CheckedAt`, `"checkedAt"` of the session's `"station"`); one that
leads to none **does not hold** (`StationStart.DoesNotHold`, `"doesNotHold"`),
and is told to the driver - the session's page says so in red, and the log: the
ticket may have gone to somebody else than the operator. A challenge is
checked once. A station of a CPO the EMP still gives no root of stays not
proven, to be checked again with the next roots; a station whose key has no
certificate holds no chain to check, and stays not proven.

**Open:** the app does not yet ask the EMP what became of a ticket shown at a
station.


## Who carries the risk

As the paper's §10.10 says: the EMP, for a ticket taken back at a station that
does not yet hold the list - bounded by the limits of a ticket, how many a
phone keeps, how long they are good, and the status lifetime; the CPO, for a
ticket its station did not check right; the driver, for a lost phone - bounded
by taking back its account key, which takes back its tickets, and the app's
lock.


## Gaps and open points

| | Where |
|---|---|
| The phone offline, the station online: the CSMS asking the EMP | [Who is offline](#who-is-offline) |
| NFC and BLE themselves, in the apps | [Step 3](#step-3---app--station-the-ticket-and-the-start-request) |
| The format of the meter values over BLE, in the paper's §10.7 | [Step 5](#step-5---app-while-it-charges) |
| How OCPI itself carries a CPO's roots to the EMP: entered by its operator for now | the paper's §13 |
| What became of a ticket shown, asked of the EMP | [Step 7](#step-7---app-afterwards) |


## What exists today

| | |
|---|---|
| EMP | the offline profile, the ticket issuers and the signed status list (EMP 8ffae1b and later); the roots of its CPOs (`GET /api/v1/tickets/operators`, EMP 1439491 and later) |
| WWCP_Core | the ticket's format and the status list, read by the EMP and a station alike (`WWCP_CoreData/ChargingTickets`) |
| Smartphone | tickets kept as the profile says ([`Smartphone.Offline.cs`](../Smartphone/Smartphone.Offline.cs)); the status list checked; the roots of the EMP's CPOs kept ([`Provider/OperatorRoots.cs`](../Smartphone/Provider/OperatorRoots.cs)), a station proven by them at once or its challenge checked afterwards; the station's challenge read, the start and stop requests of version 2, the map and the station's answer to a start and to a stop, the BLE framing, the meter values the station indicates ([`Provider/TicketStation.cs`](../Smartphone/Provider/TicketStation.cs)); the session of a charge the station started, with its meter values checked ([`Charging/StationStart.cs`](../Smartphone/Charging/StationStart.cs)); a station in its tests that checks as §10.8 says ([`SmartphoneTests/TestStation.cs`](../SmartphoneTests/TestStation.cs)) |
| Station, CSMS | nothing of it yet |
