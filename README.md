# Pipeline Watch

Windows and Linux app that watches your GitLab project's **main** pipeline, staging deploys and staging-sync emails, and sounds an alarm when something breaks.

**Install:** download `PipelineWatch.exe` from the [latest release](https://github.com/Veekash2/Work-Alert-Manager/releases/latest) and run it. You need Windows 10/11 x64 and the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). On first start it asks for your GitLab token (`read_api` scope).

**Linux (Ubuntu 22.04+ / Debian 12+, x64):** download `pipelinewatch_amd64.deb` from the same release and run `sudo apt install ./pipelinewatch_amd64.deb`, then start *Pipeline Watch* from your app menu. On other distros, or without sudo, download `PipelineWatch-linux-x64.tar.gz`, unpack it and run `./install.sh`. That installs it for your user only, and lets it update itself. The Linux version has the same dashboard and features. The differences: there's no tray icon, so closing the window minimises it and **Settings → Quit Pipeline Watch** quits; notifications use your desktop's notification system; and secrets are encrypted with a key in `~/.config/PipelineWatch` that only your user can read.

It starts with Windows (or at login on Linux), hidden in the tray. Closing or minimising the window keeps it running; to quit, right-click the tray dot → **Exit**.

## What you see
- **Hero banner:** "main is healthy" (green) or "merge build / scheduled run is failing" (red, with the failed job names). Below that: what the last merge build did and who merged it, when main last failed, and any recent staging-sync failure.
- **Quick stats:** merges today, recent merge builds passed, jobs failing now, scheduled runs, when main last failed, and staging-sync failures.
- **Deploy to staging:** the last deploy that actually ran (deploying, deployed or failed), who started it, which MR, and its job chain `plan-staging → db-checks-staging → deploy-staging → db-checks-after-deploy-staging → smoke-journey-staging`. Next to it, **Waiting to deploy** lists the builds merged since the last deploy and how long ago staging was last deployed. Click a row to open the pipeline with the deploy button.
- **Merge builds and jobs:** one card per merge to main with its author and merger. Click a card to see its jobs by stage; failed jobs are solid red tiles at the top. Click a tile to open its log.
- **Merged MRs:** every MR merged to main, who wrote it, who merged it and whether its build passed. You get a tray notification for each new merge.
- **Failure log:** every red pipeline and staging-sync email, with who's accountable.

`Passed*` means everything ran and passed, and a manual deploy step is waiting.

## Alarm
- When main goes red, a siren loops, the window pops up and the banner flashes. Click **Stop alarm / Acknowledge** to silence it.
- **Alarm length:** the sound plays for 30 seconds by default. Change it under **Settings → Alarm length** (30 s, 1 min, 5 min, 10 min, or until you dismiss it). After that the sound stops, but the pop-up and red bar stay until you dismiss them.
- **Your own sound:** **Settings → Alarm sound → Choose your own…** takes an MP3, WAV, WMA or M4A file. It loops while the alarm sounds, and **Use built-in siren** switches back.
- To stop it: click **Dismiss alarm** in the pop-up (or press Esc), use the red bar in the dashboard, or right-click the tray icon → **Dismiss alarm**.
- A failure you've dismissed doesn't sound the alarm again (you still get a quiet tray notification). For main, "the same failure" means the same failing jobs, until main goes green again. Staging emails stay quiet for 12 hours per subject, and each staging deploy alarms at most once. Dismissals are remembered across restarts.
- In **hero mode**, staging-sync emails, failed staging deploys and staging checks that fail after a deploy also sound the alarm.
- **Staging deploys:** you get a tray notification when a deploy starts, succeeds or fails, or when a check after the deploy fails. Failures are added to the Failure log, with who deployed and whose change it was. Turn the start/success notifications off in **Settings → Staging deploys**; failures always notify.

## Runners
- **Runners page:** every runner that ran a job for the project in the last 30 days, with online/offline, last contact and whether it's running a job. It's read from the project's jobs, so it works without the Maintainer role; a runner that never ran a job isn't listed.
- **Runner on this PC** (Windows, in the sidebar): turns the `gitlab-runner` service in the WSL distro `Ubuntu` off and on. It only appears on a PC that has that service. Off stops the service, so GitLab sees the PC as offline; a running job gets up to 30 minutes to finish, and the runner stays off after a restart until you turn it back on. The state shown is always read from the service.

## Staging sync emails (Gmail)
- Go to **Settings → Staging sync emails**. Enter your Gmail address and a Google **App Password**, which you can create at https://myaccount.google.com/apppasswords (it needs 2-Step Verification).
- Every 2 minutes the app reads your inbox read-only, looking for `[Staging] URGENT` emails (optionally only from a sender you set in **Only from**). It logs each one with the account, how far behind it is and what didn't complete.
- If Google Workspace blocks IMAP or app passwords for your account, your admin has to allow them.

## Updates
The app checks GitHub releases when it starts and every 6 hours. When there's a newer version, click **⬆ Update to vX** in the top bar (or **Settings → Updates → Install**); it swaps the exe and restarts. `PipelineWatch.exe --update` does the same without asking. On Linux this works for both installs: the `.tar.gz` install swaps itself in place, and the `.deb` install downloads the new `.deb` and installs it through apt, asking for your password with the system's normal prompt.

## Releasing a new version
Commit and push your changes, then push a version tag:

```powershell
git tag v1.0.4
```

```powershell
git push origin v1.0.4
```

The **Release** workflow (`.github/workflows/release.yml`) then builds `PipelineWatch.exe` on GitHub with that version, checks that no token is inside it, and publishes the release with the exe attached. Running apps pick it up within 6 hours, or on their next start.

To try the workflow without offering anyone an update, use a tag with a dash, e.g. `v1.0.4-test.1`. That becomes a pre-release, which the app ignores.

## Tokens and secrets
- The GitLab token, Gmail App Password and GitHub token are saved encrypted (Windows DPAPI, tied to your Windows account) in `%APPDATA%\PipelineWatch\settings.json`. They are never in the repo or the exe.
- Keep `GitLabToken` in `Config.cs` empty. Anything hardcoded there can be pulled out of the exe, and the release workflow refuses to publish an exe with a token inside.

## Tests

```powershell
dotnet test tests
```

They cover the runner switch with a fake command runner, so they never touch a real runner.

## Building locally

```powershell
dotnet publish -c Release -o publish
```

Linux build (from any OS): `dotnet publish linux/PipelineWatch.Linux.csproj -c Release -o publish-linux`, then `linux/packaging/build-packages.sh <version> publish-linux/PipelineWatch dist` on Linux to make the .deb and .tar.gz.

The code: `AppCore.cs` (everything the app does, shared by Windows and Linux), `Watcher.cs` (GitLab monitoring), `MailWatch.cs` (Gmail), `Updater.cs` (self-update), `MainForm.cs` (Windows window, tray, alarm pop-up), `linux/` (Linux window via Photino/WebKitGTK, sound, notifications, packaging) and `ui/index.html` (the dashboard, used by both).
