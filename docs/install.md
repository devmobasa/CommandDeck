# Installation and desktop integration

CommandDeck is a preview for Omarchy and Hyprland. It needs an Omarchy version
with shell plugins (the `omarchy plugin` command), also called Omarchy Quattro.
You can install a prebuilt release for Linux x64 or ARM64, or build it from
source. The shared frontend also has an experimental standalone Quickshell
host. The plugin installer does not support an older Omarchy without shell
plugins.

## Install a release

A release is a ready-to-run program. It is compiled ahead of time, so you do
not need .NET.

### Release requirements

- Omarchy with shell plugins, Quickshell, and Hyprland. Run the installer in
  your graphical session, as your own user. It refuses to run as root.
- A systemd user manager, `jq`, and the ICU library. CommandDeck loads ICU when
  it runs. On Arch: `sudo pacman -S --needed jq icu wl-clipboard`.
- glibc 2.39 or later. The release program is built on Ubuntu 24.04, which has
  glibc 2.39. It runs only with that glibc or a newer one. Arch and Omarchy
  have a newer glibc.

The quick install command with `--dry-run` checks these requirements, the
release files, and the hotkey. It changes nothing.

### Quick install

Run this command in your Omarchy desktop session:

```bash
curl -fsSL https://raw.githubusercontent.com/devmobasa/CommandDeck/main/scripts/install-release.sh | bash
```

The script, `scripts/install-release.sh`, selects the newest published release,
previews included, and detects Linux x64 or ARM64. It downloads the archive and
its checksum to `~/.cache/commanddeck`, verifies SHA-256, and runs the
release's installer. It removes the download on exit and returns the
installer's exit status. It needs Bash, `curl`, `jq`, `tar`, and coreutils.

Bash runs a piped script one complete command at a time. The script only
defines functions until its last line, and that line is one braced command that
starts it. So if the download stops early, Bash runs nothing, and never runs the
script without the options that you gave. A pipe returns the exit status of
Bash, not of `curl`: when the download fails, `curl` prints the error, nothing
runs, and the status is still 0. To read the script before you run it, or to
get a failing status in your own scripts, download it first:

```bash
curl -fsSL https://raw.githubusercontent.com/devmobasa/CommandDeck/main/scripts/install-release.sh -o install-release.sh &&
  less install-release.sh &&
  bash install-release.sh
```

In a script, leave out `less`. Then a failed download stops the command with
the status of `curl`.

Put options after `bash -s --` when you pipe the script, or after
`install-release.sh` when you downloaded it:

| Option | Effect |
|---|---|
| `VERSION` | Install this release, for example `v0.1.0-preview.2`. This can also install an older release. The v0.1.0-preview.1 installer binds `CTRL + SPACE` unless you pass `--hotkey`, so it replaces a different saved chord. |
| `--check` | Show the installed and the newest version. Change nothing. |
| `--force` | Install again, also when that version is installed. |
| `--dry-run` | Download and verify the release, check its requirements, and change nothing. It checks the release also when a real run would change nothing. |
| `--hotkey="SUPER + SPACE"` | Bind this chord. Passed to the release's installer. |
| `--reset-config` | Move the configuration to a backup first. Passed to the release's installer. |
| `--uninstall` | Remove CommandDeck. See [Uninstall](#uninstall). |

The script uses the same installer and rollback behavior as the manual steps
below.

### Download, check, and install manually

On the [releases page](https://github.com/devmobasa/CommandDeck/releases),
download the archive for your CPU and its `.sha256` file. Use `linux-x64` for
x86-64 and `linux-arm64` for ARM64. Set `version` to the release that you
downloaded, then check, extract, and install it:

```bash
version=v0.1.0-preview.2
sha256sum -c commanddeck-$version-linux-x64.tar.gz.sha256
tar -xzf commanddeck-$version-linux-x64.tar.gz
cd commanddeck-$version-linux-x64
./install.sh --dry-run
./install.sh
```

`sha256sum -c` must print `OK`. If it does not, download the files again.

The installer stops the running daemon, then:

1. Installs the binary, its libraries, and the picker in
   `~/.local/share/commanddeck`, and links `~/.local/bin/commanddeck`. It
   lists these files in `.installed-files` there. An update removes the
   listed files that the new release no longer has.
2. Installs `commanddeck.service` in `~/.config/systemd/user`.
3. Creates the default configuration if you do not have one.
4. Installs the Omarchy plugin in `~/.config/omarchy/plugins/local.commanddeck`.
5. Checks that the installed binary and plugin match the release.
6. Indexes your folders and preserves Settings shortcuts. Fresh installs use Ctrl+Space.
7. Imports the session environment, then enables and starts the service.
8. Reloads Hyprland, restarts the Omarchy shell, and enables the plugin.
9. Checks the live installation with `commanddeck doctor` and a test search.

The Omarchy shell restart makes the bar and other shell parts reload for a
moment.

If a step fails, or you interrupt the installer (for example with Ctrl+C), it
undoes its changes. It puts back the previous program folder, the
`~/.local/bin/commanddeck` link, the service file, the configuration, the
plugin, and the hotkey files. If a Hyprland file is a symlink, it also puts back
the file that the link points to. Then it returns the service to its earlier
enabled and running state. A failed first install removes everything that it
added. The installer does not undo the catalog rebuild.

The installer keeps plugin, binding, and configuration backups under
`~/.local/state/commanddeck/`.

| Option | Effect |
|---|---|
| `--dry-run` | Check the requirements, the release files, and the hotkey. Show what would be installed, and change nothing. |
| `--hotkey="SUPER + SPACE"` | Set the launcher chord explicitly. Without this option, keep saved shortcut choices. Fresh installs use `CTRL + SPACE`. |
| `--reset-config` | Move the CommandDeck configuration folder to `~/.local/state/commanddeck/config-backups/`, then create the default configuration. Catalog and other state stay. |
| `--from=DIR` | Install a different publish folder. The default is the release's `bin/` folder. |

Add `~/.local/bin` to PATH if it is absent.

### Update a release

Run the quick install command again. It compares the installed version with
the newest release:

- The same version is installed: it changes nothing. Add `--force` to install
  it again.
- An older version is installed: it updates. The installer replaces the binary,
  the plugin, and the service file. It keeps your configuration and your state,
  rebuilds the catalog, and restarts the daemon and the Omarchy shell. If the
  plugin changed, it backs up the previous plugin under
  `~/.local/state/commanddeck/plugin-backups/`.
- A newer version is installed, for example a build from source: it changes
  nothing, also with `--force` or `--hotkey`. Pass a version to install that
  release. To change only the hotkey, run `commanddeck hotkey install --chord CHORD`.

`--check` shows the installed and the newest version without changes. You can
also download and extract the new release, then run its `./install.sh`.

### Uninstall

Run the quick install command with `--uninstall`:

```bash
curl -fsSL https://raw.githubusercontent.com/devmobasa/CommandDeck/main/scripts/install-release.sh | bash -s -- --uninstall
```

It removes only what the installer created. Before the first change, it
checks that `systemctl` reaches your systemd user manager and, when Hyprland
runs, that `hyprctl` reaches it. If a check fails, nothing changes. Then:

1. It stops and disables the service. If the daemon keeps running, it stops
   there and removes nothing else.
2. It removes the hotkey with `commanddeck hotkey remove`, then deletes the
   Settings shortcut module and the `.bak` copies that CommandDeck generated.
   If the binary is missing or does not run, it deletes the generated
   `commanddeck.lua`, and the guarded require line stays in `hyprland.lua`,
   where it does nothing. Then it reloads Hyprland.
3. It disables the plugin when Omarchy lists it as enabled, and moves its
   folder to `~/.local/state/commanddeck/plugin-backups/`. If the disable
   fails, it stops there, and the plugin, the service file, and the program
   stay.
4. It removes the service file and reloads the systemd user manager.
5. It removes `~/.local/bin/commanddeck` when it links to this installation.
   In `~/.local/share/commanddeck`, it removes the files in
   `.installed-files`, the list that the installer keeps. An installation
   from before that list loses exactly the files that v0.1.0-preview.1 and
   v0.1.0-preview.2 installed. It keeps the folder when other files remain.
6. It restarts the Omarchy shell.

Add `--dry-run` to see what it would remove.

To uninstall by hand, run these commands. The first command needs
`~/.local/bin` on your PATH. If `commanddeck` is not found, run
`~/.local/bin/commanddeck hotkey remove` instead.

```bash
commanddeck hotkey remove
hyprctl reload
omarchy plugin disable local.commanddeck
systemctl --user disable --now commanddeck.service
rm ~/.config/systemd/user/commanddeck.service
systemctl --user daemon-reload
rm -r ~/.config/omarchy/plugins/local.commanddeck
omarchy restart shell
rm ~/.local/bin/commanddeck
rm -r ~/.local/share/commanddeck
```

Both ways keep your configuration and state. The state folder holds the
catalog, history, customizations, and the plugin, binding, and configuration
backups. To also delete them:

```bash
rm -r ~/.config/commanddeck ~/.local/state/commanddeck
```

## Build from source

### Prerequisites

- The .NET SDK pinned in [global.json](../global.json).
- A native build toolchain, Clang, zlib, SQLite, and ICU.
- Omarchy with shell plugins (`omarchy plugin`), Quickshell (`qs`), and Hyprland.
- A systemd user manager, `hyprctl`, `xdg-open`, `jq`, and `wl-copy`.
- ShellCheck for repository validation and Bubblewrap for isolated extensions/AI.
- Qt 6 `qmllint` and `qmltestrunner` for desktop validation.

On Arch:

```bash
sudo pacman -S --needed base-devel clang zlib sqlite icu shellcheck bubblewrap wl-clipboard jq
```

Optional PDF/document content extraction needs `poppler`/`pandoc` and explicit
configuration. The calculator needs no optional dependency. AI CLIs, Ollama, HEY,
and Herdr are separately installed optional integrations.

### Get the source

```bash
git clone https://github.com/devmobasa/CommandDeck.git
cd CommandDeck
```

### Install the pinned SDK

Use a .NET SDK installation that satisfies `global.json`. If your package manager
does not provide that version, the
[Microsoft installer](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-install-script)
can read the pin directly:

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/commanddeck-dotnet-install.sh
bash /tmp/commanddeck-dotnet-install.sh --jsonfile global.json --install-dir "$HOME/.dotnet"
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$DOTNET_ROOT:$PATH"
```

Keep these environment settings in your shell configuration if you use this
SDK installation for later builds. The installer does not install native system
dependencies. With the SDK available, continue:

```bash
dotnet --version
dotnet restore CommandDeck.slnx --locked-mode
./scripts/build.sh
./scripts/test.sh
```

Inspect [the configuration example](../config/commanddeck.example.jsonc).
Default roots index home filenames/paths, including hidden files, and enable
content search in selected document/configuration roots. Credential exclusions
remain active, and built-in [excluded folders](configuration.md#excluded-folders)
skip caches, package stores and container layers. Narrow roots before the first
reindex if you prefer.

### Complete user-local installation

Run inside your graphical session:

```bash
./scripts/reinstall-all.sh
```

The script validates the repository and publishes the Native AOT build to
`artifacts/publish/RID`. Then it runs `scripts/install.sh` on that folder, the
same installer that a release uses. It follows the
[manual installation steps](#download-check-and-install-manually). It finishes when
the plugin has registered the hotkey's global shortcut. Pass
`--hotkey="SUPER + SPACE"` (or another chord) to set the launcher chord explicitly.
Without it, upgrades keep the launcher chord, removed bindings, replacements,
and shared bindings saved in Settings. Fresh installs use Ctrl+Space.
Existing configuration is preserved. Plugin, binding, and configuration
backups are kept under `~/.local/state/commanddeck/`.

Add `~/.local/bin` to PATH if it is absent. The installer requires a working
Omarchy session; it does not install a compositor or Omarchy itself.

`./scripts/reinstall-all.sh --reset-config` moves the CommandDeck configuration
directory to `~/.local/state/commanddeck/config-backups/` and regenerates
defaults. Catalog and other state stay. Other options after the RID go to
`scripts/install.sh` unchanged.

## Manual installation

Publish and install the binary/assets:

```bash
./scripts/publish-aot.sh linux-x64
./scripts/install-local.sh linux-x64
commanddeck config init
```

`install-local.sh` also accepts a publish folder, such as the `bin/` folder of
an extracted release.

Review `~/.config/commanddeck/commanddeck.jsonc`, then install the service:

```bash
mkdir -p ~/.config/systemd/user
install -m644 packaging/systemd/commanddeck.service ~/.config/systemd/user/commanddeck.service
systemctl --user daemon-reload
systemctl --user import-environment HYPRLAND_INSTANCE_SIGNATURE WAYLAND_DISPLAY XDG_CURRENT_DESKTOP XDG_SESSION_TYPE PATH
commanddeck reindex
systemctl --user enable --now commanddeck.service
```

Import only environment names present in your graphical session. If using custom
XDG locations, inspect the service's executable and writable paths and provide
a user-unit override.

Install/validate the plugin:

```bash
./scripts/install-omarchy-plugin.sh
omarchy-shell shell rescanPlugins
omarchy plugin enable local.commanddeck
omarchy restart shell
omarchy-shell shell toggle local.commanddeck '{}'
```

The manual plugin installer backs up an existing plugin but does not add a
binding or enable it. Add the hotkey with the installed binary:

```bash
commanddeck hotkey check --chord "SUPER + SPACE"    # validate only; changes nothing
commanddeck hotkey install                          # preserve saved choices; fresh default: Ctrl+Space
commanddeck hotkey install --chord "SUPER + SPACE"  # or another chord
hyprctl reload
hyprctl configerrors
```

The command writes CommandDeck's own generated module,
`~/.config/hypr/commanddeck.lua`:

```lua
hl.unbind("CTRL + SPACE")
hl.bind("CTRL + SPACE", hl.dsp.global("commanddeck:toggle"), { description = "CommandDeck" })
```

It also adds one line to `~/.config/hypr/hyprland.lua`, directly after
`require("hypr.bindings")`, so the chord replaces a personal binding of the same
keys:

```lua
if package.searchpath("hypr.commanddeck", package.path) then require("hypr.commanddeck") end -- CommandDeck hotkey
```

The guard keeps the rest of `hyprland.lua` loading if the module is deleted.
Hyprland's global dispatcher sends `commanddeck:toggle` to the shortcut the
plugin registers inside `omarchy-shell`, so a key press starts no process. The
standalone host does not register the shortcut.

Rerunning the command changes nothing when the module and line are current; it
never adds a second require line. Without `--chord`, it preserves Settings
overrides, launcher suppression, and shared bindings. An explicit chord updates
the generated modules and saved shortcut state together. Changes to user
configuration files are backed up under `~/.local/state/commanddeck/binding-backups/`.
Generated shortcut files keep a `.bak` copy.
The command also removes the `-- BEGIN COMMANDDECK CTRL SPACE` block that earlier
installers appended to `~/.config/hypr/bindings.lua`. If `bindings.lua` already
binds the chord to CommandDeck itself, the command leaves your binding in place
and writes nothing; for the default chord, `commanddeck doctor` then accepts that
binding instead of the module. Validate Ctrl+Space before choosing a replacement for your
desktop's existing Super+Space binding.

## Check and troubleshoot

```bash
commanddeck version
commanddeck doctor
commanddeck status --json
systemctl --user status commanddeck.service
journalctl --user -u commanddeck.service -n 100 --no-pager
omarchy plugin validate ./qml
```

When the Herdr server is stopped or its app window is closed, the daemon logs
`event=herdr.unavailable` or `event=herdr_app.unavailable` at Info level.
Each client logs this once until recovery. A status check that reports a stopped
server keeps the notice suppressed. Other failures
log a warning with `event=herdr.command_failed` or `event=herdr_app.command_failed`,
the command outcome and the first error line. Read both levels with
`journalctl --user -u commanddeck.service -g 'herdr(_app)?\.(command_failed|unavailable)'`.

`commanddeck doctor` also reads the desktop wiring without changing it. It
checks that the plugin is installed and enabled in `~/.config/omarchy/shell.json`,
and that `commanddeck.lua` exists and `hyprland.lua` requires it once. In a
Hyprland session, it also checks that `hyprctl -j binds` shows the CommandDeck
chord and `hyprctl -j globalshortcuts` lists `commanddeck:toggle`. These checks
only warn or skip, so they never fail `doctor`. Each warning prints a `Fix:` line.

**Settings → Diagnostics** shows the same status without a terminal: version,
process, start time, socket, catalog counts, database size, index state, and
how the most recent searches performed. Search timings give the median, p95,
and slowest of the last 200 searches, then each provider's p95 and slowest run,
slowest first, with how many of its runs hit the deadline. Only durations are
kept, in memory; no search text is recorded, and private searches are not
counted. Every value has a **Copy** button, and **Copy debug info** copies the
whole page as plain text for a bug report. The page asks the running daemon;
`commanddeck status` runs in its own process, so it has no search timings.

- No files: check roots/exclusions, run `commanddeck reindex`, and inspect
  `commanddeck index status`.
- No windows/workspaces: import the graphical session environment and restart
  `commanddeck.service`.
- No copy: check `command -v wl-copy` and the Wayland session.
- No overlay: inspect plugin validation and shell diagnostics; check that the
  daemon and `commanddeck` on the shell PATH match the installed frontend.
- Hotkey does nothing: run `commanddeck doctor` and follow its `Fix:` lines.
  Usually `commanddeck hotkey install` and `hyprctl reload` repair the binding.
  If `hyprctl globalshortcuts` does not list `commanddeck:toggle`, the shell has
  not loaded the plugin; run `omarchy restart shell`.
- AI failure: review [AI prerequisites](ai.md). Never print a key
  while checking systemd credential/environment setup.
- Slow daemon start: each start logs one `event=daemon.startup` line. It gives
  the milliseconds spent in each startup stage, and `ready_ms` from the start
  of the command to just before the socket opens. It has no paths or content.
  Read it with `journalctl --user -u commanddeck.service -g daemon.startup`.

Test open/type, arrows, Enter, actions, Escape, reopen, and immediate typing
after a mouse click. Multi-monitor focus, real clipboard ownership, compositor
previews, and recovery require a live Wayland session; offscreen tests alone
do not prove them.

## Disable or roll back

Each release can add a database migration, and an older build refuses a newer
database. Before installing a build over an existing one, keep a consistent copy
of the database so you can roll back:

```bash
mkdir -p ~/.local/state/commanddeck/db-backups
sqlite3 ~/.local/state/commanddeck/commanddeck.db \
  ".backup '$HOME/.local/state/commanddeck/db-backups/commanddeck.db'"
```

Once the new version has worked reliably for a while, you can delete the backup.

To roll back, stop the service, restore that copy over `commanddeck.db`, and
install the earlier build.

```bash
commanddeck hotkey remove
hyprctl reload
omarchy plugin disable local.commanddeck
omarchy restart shell
systemctl --user disable --now commanddeck.service
```

`commanddeck hotkey remove` deletes the require line and the generated
`commanddeck.lua`, after backing up `hyprland.lua`. It leaves a `commanddeck.lua`
that it did not generate. To restore a previous plugin or binding file instead,
copy it from the recorded backups, then reload Hyprland and rescan/restart the
shell. Do not erase user config, catalog, private stores, or credentials as part
of a binary/plugin rollback.

## Standalone host and ARM64

With the daemon running on Hyprland:

```bash
qs -p ./qml
# Another terminal:
qs ipc -p ./qml call commanddeck toggle '{}'
```

See [the standalone host guide](../qml/quickshell-standalone/README.md).
Other compositors require frontend adapters and backend providers.

The publish script accepts `linux-arm64`, but build/runtime smoke and installed
acceptance need a matching ARM64 host. Cross-publishing alone is not platform
support evidence. The release workflow builds `linux-arm64` on a native ARM64
runner, so its publish smoke runs there. Installed desktop acceptance on ARM64
is not yet recorded.

### Shortcut changes from Settings

Settings → Shortcuts writes desktop changes to `~/.config/hypr/commanddeck_keys.lua`.
The generated `commanddeck.lua` loads this optional module after the original bindings, then binds the launcher
and defines the recording submap. Shared keys keep other literal actions; edits are refused when an action cannot be recreated.
For a manual launcher hotkey, the first desktop change adds a support-only module and its require line;
it leaves the manual launcher binding intact. The launcher hotkey stays read-only.
The source of truth is `$XDG_STATE_HOME/commanddeck/shortcut-overrides.json`
(default `~/.local/state/commanddeck/shortcut-overrides.json`). The Lua file is derived from that JSON.
CommandDeck keeps one `.bak` beside each replaced shortcut file and reloads Hyprland after a change.
A failed write or reload restores the previous files and reports an error in Settings.

Use a row's restore button for one change, or **Reset all…** in the Desktop **…** menu for all changes.
Reset all empties the JSON state and removes the derived keys module. Deleting the keys module also
stops desktop overrides on the next reload; delete the JSON state too to discard the saved changes.
When uninstalling manually, remove both files along with `commanddeck.lua` and its require line.
The optional require line is safe when the keys module is absent. User bindings and Omarchy defaults
are never edited by the Settings editor.
