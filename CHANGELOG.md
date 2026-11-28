# Changelog

## 0.2.4 — 2026-11-28

- **The track map recovers from a failed download.** If the archive could not be reached when
  a circuit's outline was first built (network not up yet after the laptop wakes, a slow
  answer, a timeout), PitWall treated it as "Formula 1 has nothing for this circuit" and did
  not look again for 15 minutes, with the panel saying so. Seen at Lusail during qualifying.
  A failed download is now retried after 15 seconds, backing off to 5 minutes, and the panel
  keeps saying it is drawing the circuit. Only an archive that really has no sessions for the
  circuit waits 15 minutes.
- One archived session failing to download no longer stops the build: it tries the next one,
  up to six, across this season and the two before.
- **PitWall writes a log**: `%LOCALAPPDATA%\PitWall\logs\pitwall.log`, with the previous run
  kept as `pitwall.old.log`. The desktop app has no console, so problems like this one left
  nothing to look at. It never contains the F1 TV token.
- Server tests for the track map: a build, a failed download that recovers, and a circuit with
  no archived sessions.

## 0.2.3 — 2026-10-25

- `PitWall.exe --update` installs the newest release from the command line, for headless setups
  and scripts. The tray and the controls drawer already did this with a dialog.

## 0.2.2 — 2026-10-25

- **The track map no longer gets stuck empty.** The dashboard gave up asking for the circuit
  outline after 30 seconds, but the first build of a circuit downloads a whole archived session
  and can take longer — after that the panel stayed on "Drawing the circuit…" for the rest of the
  session even once the server had it. It now keeps asking (quickly at first, then slowly), and
  the server answers 202 while it is building and 204 when there is nothing to build from, so the
  panel can say which. The request no longer blocks while a build runs.
- **Update from GitHub releases.** Tray icon → *Check for updates…*, or the controls drawer
  (`D`) → *Software update*. PitWall checks its own releases, shows what is new, downloads the
  exe, verifies it against the release's `SHA256SUMS.txt`, and installs it on restart. Nothing is
  downloaded or replaced without being asked; a failed checksum is discarded.
- Releases are published by tagging `vX.Y.Z`, with the exe and its checksum attached.

## 0.2.1 — 2026-10-25

Formula 1 put live timing and the session archive behind the F1 TV paywall on 15 October 2026.
PitWall stopped working that day; these are the fixes.

- **Live timing reconnects again.** The SignalR client's own requests were answered with
  CloudFront 403 because they carried no product identity; PitWall now names itself on the
  negotiate request and the websocket, as it already did on every other call.
- **The archive is sent the F1 TV token.** Schedules, replays and track maps fetch
  `livetiming.formula1.com/static`, which now answers 401 without a subscription. They were
  failing silently and looking like empty sessions.
- **A rejected token is no longer dropped.** The old behaviour fell back to the public feed for
  the rest of the run, which now carries nothing — and it stayed in that state until restart.
  401 (sign in again) and 403 (network refused) are told apart and explained.
- A second `--headless` run says PitWall is already running instead of exiting silently.
- SignalR packages 10.0.12 → 10.0.14 (CVE-2026-70159, high severity).
- Copy throughout no longer claims timing works without an F1 TV subscription.

## 0.2.0 — 2026-09-11

- **Connect F1 TV pop-up** in the dashboard: explains what the subscription unlocks, opens the sign-in
  window, follows it through *waiting → checking with the timing feed → connected*, and shows the plan and
  how long the sign-in lasts. Opens by itself at start-up when you're not signed in (can be turned off) and
  again if the sign-in expires. Reachable from the top-bar F1 TV chip, the track map, the controls drawer
  and the tray.
- **New sign-in window**: PitWall's frame around Formula 1's own page, with step chips, clear status
  (no subscription, expired cookie, offline with retry) and Cancel/Esc. Non-modal, so timing keeps updating.
- Sign-out also clears the Formula 1 cookies in PitWall's browser profile, so the next sign-in starts fresh.
- Paste-a-token option for browser-only and `--headless` setups (`POST /api/auth`, sealed, never echoed).
- `PitWall.exe --connect` opens the sign-in pop-up at start-up.
- `build.cmd` (double-click build), `build.cmd -Install` and `scripts/install.ps1` (Start menu/desktop
  shortcuts, uninstall), and a step-by-step guide in `docs/BUILD.md`.

## 0.1.0 — 2026-09-11

First release.

- Two-screen launcher (`PitWall.exe`): dashboard on one display, F1 TV in Edge app mode on the other,
  first-run screen setup, swap screens, tray menu, single-file self-contained build.
- Live timing over Formula 1's SignalR Core feed, with an optional F1 TV subscription token for car
  positions, telemetry, championship projection and pit-lane data. The token is sealed with DPAPI.
- Replay of any archived session at 1–30× with seeking.
- Dashboard panels: timing tower with sectors and mini-sectors, track map built from GPS traces,
  driver focus card, tyre strategy with stint pace trend, race control, team radio, weather with
  circuit forecast, championship projection/standings, news ticker.
- Weekend page: schedule in local time with countdown, standings, news, season calendar.
- Broadcast delay to line the timing up with the video.
