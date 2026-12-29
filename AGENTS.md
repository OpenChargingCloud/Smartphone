# Working on Smartphone

Smartphone is the smartphone of an EV driver in the OpenChargingCloud: a
[WWCP_Node](https://github.com/OpenChargingCloud/WWCP_Node) that stands in for the apps
on Android and iOS. It has a map of charging stations and charging sessions, an account
at an e-mobility provider (EMP) with charging tickets, and a web interface. Use English
for code, comments, documentation and commit messages.

## Start here

- Check `git status` and `git diff` before editing. Keep changes you did not make.
  Several sessions may work in the same checkout and share its index.
- This repository is not built alone.
  [SmartphoneCLI](https://github.com/OpenChargingCloud/SmartphoneCLI) pins it beside
  the libraries it references as `..\..\<sibling>`: ChargyCore.NET, Hermod, Norn, Styx,
  Urdr, WWCP_Node and WWCP_POI. Build and test from there.
- Read the document in `docs/` that covers your topic. Each walks through one flow step
  by step, names the white paper section it follows, and ends with its open points.
- The README's table says in detail what each directory holds.

## Find the right file

| Area | Where |
| --- | --- |
| The node: names, port, certificates, security headers | `Smartphone/Smartphone.cs` |
| The phone, by topic | `Smartphone/Smartphone.*.cs` (Charging, Provider, Offline, LiveLinks, Payments, Map, RoamingNetwork, RoamingStatus, Evidence) |
| Resources and roles | `Smartphone/SmartphoneAccess.cs` |
| The map and its stations | `Smartphone/Map/` |
| A roaming network: trust anchor, trusted keys, proofs | `Smartphone/Roaming/` |
| The EMP: account, client, tickets, start and stop requests, stations offline, CPO roots | `Smartphone/Provider/` |
| Charging sessions, live links, signed meter values, tariffs | `Smartphone/Charging/` |
| The JSON API | `Smartphone/HTTPAPI/` |
| The command line | `Smartphone/CommandLine/` |
| The web interface (TypeScript, SCSS, lit-html, Leaflet, webpack) | `Smartphone/Frontend/` |
| Tests, and the stand-ins they run against | `SmartphoneTests/` (`TestEMSP`, `TestCPO`, `TestRoamingNetwork`, `TestStation`) |
| The flows, step by step | `docs/` |

## Rules to keep

**Trust**

- A valid signature and a trusted key are two different statements. Show nothing a
  station says (its tariffs, prices, meter keys, web payment page) before its proof is
  checked against the identity keys an administrator trusted. Setting an anchor trusts
  none of them.
- Check every signed meter value as it comes. Use the key the proof gives for the meter
  at the time it was measured. Keep the signed document as it came.
- A wrong value stops the session. A value that cannot be checked stays unchecked, and
  the session says why. Never let it count as good.
- A value has to name what identified the charging: the payment reference of the page,
  or the ticket's id (under OCPP 1.6 its first 20 characters).
- Take what a provider reports only where it is of that start.
- A station proven by the roots of its CPO is proven. A station that leads to none of
  them is shown no ticket. A station whose CPO has no root held is started unproven, and
  its challenge is checked afterwards (Charging Tickets §13).

**State and storage**

- Keys, tickets and the provider's roots are written owner-only (`TryWriteOwnerOnly`).
- A ticket is kept as shown before it is sent. A ticket shown is never shown again.
- A session's status is computed when asked (`ChargingSession.StatusAt`), not stored.
- Format and parse times, numbers and ids with `CultureInfo.InvariantCulture`. Read
  stored JSON with `DateParseHandling.None`.

## Build and test

From the SmartphoneCLI checkout, with the .NET 11 SDK and Node 22 or newer:

```sh
dotnet build SmartphoneCLI.slnx
dotnet test libs/Smartphone/SmartphoneTests/SmartphoneTests.csproj --no-build
npm --prefix libs/Smartphone/Smartphone/Frontend run typecheck
npm --prefix libs/Smartphone/Smartphone/Frontend run typecheck:test
npm --prefix libs/Smartphone/Smartphone/Frontend test
```

- The build runs `npm ci` and `npm run build` for the frontend itself whenever its
  inputs changed (`Smartphone/Smartphone.csproj`).
- Give every test run a hard limit, e.g. `timeout 1500 dotnet test ...`.
- A test that follows a station reads until the station's channel ends. End it with
  `station.OutOfReach()`, or the run hangs instead of failing.
- Measurement times in tests come after the network keys are trusted. A value measured
  earlier finds no attested key and stays unchecked.
- A stand-in misbehaves through its `Misbehave` property. Add a case there for a new
  failure rather than a new fake.
- The frontend's tests run with Node's test runner and happy-dom. They import
  `../../../WWCP_Node/Frontend/test/resolve.ts`, and `@node/*` is WWCP_Node's frontend.
- TypeScript stays at 6 as long as ts-loader does not build with 7. Run `npm audit` after
  package updates. Fix a vulnerable transitive package by an `overrides` entry in
  `package.json`.
- CI runs in SmartphoneCLI: on Windows and in a Debian 13 container.

## Style

Follow the code around you: block-scoped namespaces, `#region` sections, framework type
names (`String`, `Byte`, `Boolean`), aligned declarations, parameters in PascalCase, and
XML documentation on public members. New source files start with the AGPL header of the
existing ones. A comment says why, not what. Error and log messages are whole sentences
that say what happened and why. Names of tests are sentences of what holds:
`AWrongMeterValueStopsTheChargeAtTheStation`.

Commit messages:

- The subject is one sentence that says what changed, from the driver's point of view,
  with the white paper section it follows.
- The body is wrapped at 72 columns and names the tests and their counts.
- Commits are signed. Do not bypass signing.

## Prepare the change

- Add a test that fails without the change, in the .NET tests or the frontend's.
- Update the document in `docs/` the change touches, and the README's table where a
  directory gains a part.
- Stage files by path, never `git add -A`, and check `git diff --cached --stat` before
  committing: the index may hold another session's files.
- Do not commit or push unless you are asked to. Push to all three remotes: `origin`,
  `git1` and `git2`. Then advance the pin in SmartphoneCLI.
- State which checks you ran and which you left out.
