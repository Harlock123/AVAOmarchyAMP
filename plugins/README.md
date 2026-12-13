# Plugins

AVAOmarchyAMP runs plugins written in Lua (5.2, through MoonSharp) and WebAssembly plugins built for
cliamp (its plugin ABI 1, through WACS), both in managed code, so there's nothing native to install.
A plugin reacts to what the player does: it can show messages, keep notes, call web services
and, if you allow it, control the player. The five folders here are examples:

| Plugin | Permissions | What it does |
|---|---|---|
| `hello` | none | Shows what's playing in the status bar and counts tracks. Start here. |
| `sleep-timer` | control | `plugins call sleep-timer start 30`: fades out and stops after 30 minutes. |
| `listenbrainz` | http | Scrobbles to ListenBrainz (needs your user token in its settings). |
| `webhook` | http | Posts each new track as JSON to an address you choose. |
| `wasm-hello` | none | Hello in WebAssembly, written by hand in cliamp's ABI (see [WebAssembly](#webassembly-cliamps-plugins)). |

## Installing one

Copy its folder into the plugins folder, then turn it on in **Plugins** (beside Theme) or from a
terminal:

```bash
cp -r plugins/hello ~/.config/AVAOmarchyAMP/plugins/      # Windows: %APPDATA%\AVAOmarchyAMP\plugins
AVAOmarchyAMP plugins reload
AVAOmarchyAMP plugins enable hello
```

`AVAOmarchyAMP plugins folder` prints where the folder is. Turning a plugin on approves it as it is
now: if any of its files change, it waits until you turn it on again.

## Writing one

A plugin is a folder whose name is its id (lower case letters, digits, `-` and `_`), with a
`plugin.json` and a `main.lua`:

```json
{
  "name": "My plugin",
  "version": "1.0",
  "description": "One or two sentences, shown in the Plugins dialog.",
  "permissions": ["http"],
  "fields": [
    { "key": "url", "label": "Post to" },
    { "key": "token", "label": "API token", "secret": true }
  ]
}
```

`permissions` can list `control` (play, pause, volume, the playlist…), `http` (web requests) and
`notify` (desktop notifications). Everything else needs none. `fields` are settings the user fills
in, in the Plugins dialog or with `AVAOmarchyAMP plugins set ID KEY VALUE`; a secret field shows
as dots. Changing a setting restarts the plugin. `main` names another Lua file to start from, and
`runtime` is `"lua"` (the default) or `"wasm"` (below).

```lua
amp.on("track.change", function(track)
  amp.message("Now playing: " .. track.name)
end)

amp.command("hello", function(args)
  return "Hello, " .. (args[1] or "world")
end)
```

`AVAOmarchyAMP plugins call my-plugin hello you` runs that command and prints what it returns (a
table prints as JSON). `AVAOmarchyAMP plugins logs my-plugin` shows its log, which also has any
error with its line number.

## Events

`amp.on(name, function(payload) ... end)`; several handlers for one event all run, in order.

| Event | Payload |
|---|---|
| `app.start` | `{}`: the plugin has just started (also after a reload or a settings change) |
| `app.quit` | `{}`: the player is closing; there's about a second left |
| `track.change` | a track (below) |
| `track.scrobble` | a track, plus `played_secs`: half of it, or 4 minutes, has been heard (tracks over 30 s; not radio) |
| `playback.state` | `{status, position, duration, track, stream_title}` on every change, and each second while playing; `status` is `playing`, `paused`, `starting` or `stopped` |
| `playback.stop` | `{}`: Stop was pressed |
| `queue.end` | the track that finished, when the playlist ran out (`{}` if none) |
| `stream.title` | `{title, station}`: a station's "now playing" changed |
| `player.volume` | `{volume}` (0 to 100) |
| `player.mode` | `{shuffle, repeat, mono}`; `repeat` is `off`, `all` or `one` |

A track is `{name, title, artist, path or url, duration, live, stream_title, source, track_number}`.
`name` is what the player shows; `artist` and `title` come from splitting it at " - " (so `artist`
is missing when there's no dash). `duration` is in seconds and missing for radio.

## The `amp` table

| Call | Does |
|---|---|
| `amp.id`, `amp.name`, `amp.version` | the plugin's own, from plugin.json |
| `amp.on(event, fn)` | handle an event |
| `amp.command(name, fn)` | a command for `plugins call`; `fn` gets the arguments as a list of strings |
| `amp.player()` | the player's state: the same as `AVAOmarchyAMP status --json` gives under `state` |
| `amp.track()` | what's playing, or nil |
| `amp.playlist()` | the playlist |
| `amp.message(text, seconds)` | show a message in the status bar (4 seconds by default) |
| `amp.log(...)`, `amp.warn(...)`, `amp.error(...)` | write to its log; `print` logs too |
| `amp.config` | its settings, every field a string (`""` when unset) |
| `amp.store.get(key)`, `.set(key, value)`, `.delete(key)` | values kept between runs (anything JSON can hold; 1 MB in all) |
| `amp.after(seconds, fn)`, `amp.every(seconds, fn)` | timers (at most 64, at least 0.05 s); both return an id |
| `amp.cancel(id)` | stop a timer |
| `amp.time()` | the time, in milliseconds since 1970 (UTC) |
| `amp.json.encode(value)`, `amp.json.decode(text)` | JSON; a table with keys 1..n is a list |
| `amp.md5(s)`, `amp.sha256(s)`, `amp.hmac_sha256(key, s)` | hex digests |
| **control** | |
| `amp.control(command, ...)` | any command the CLI takes, such as `amp.control("repeat", "all")` |
| `amp.play()`, `pause`, `toggle`, `stop`, `next`, `prev` | shortcuts for those |
| `amp.volume(n)`, `amp.seek(t)`, `amp.speed(x)`, `amp.eq(name)` | with the CLI's arguments (`"+5"`, `"1:30"`…) |
| `amp.add(path or url, ...)` | add to the playlist |
| **http** | |
| `amp.http.get(url, headers)` | returns `{status, body, headers}` |
| `amp.http.post(url, body, headers)` | a table body is sent as JSON |
| `amp.http.request{method, url, headers, body, timeout}` | anything else (`timeout` 1 to 60 s, default 15) |
| **notify** | |
| `amp.notify(title, body)` | a desktop notification (notify-send on Linux; the status bar on Windows) |

A call that fails raises a Lua error, so wrap one you expect might fail in `pcall`:

```lua
local ok, answer = pcall(amp.http.get, "https://example.com/")
if not ok then amp.warn(answer) end
```

## Limits

- Plugins run in a sandbox: no `io`, `os.execute`, `require`, `load` or `dofile`. They reach files,
  the network and the player only through `amp`.
- Each plugin has its own thread, so a slow one doesn't hold up the player or the others. Events
  wait in a queue (256 at most; newer ones are dropped while it's that far behind).
- A handler or timer may run for 5 seconds, and a command for 30, not counting time spent waiting
  on `amp` calls such as web requests. Past that, the plugin is stopped until it's reloaded.
- Web responses are cut off at 4 MB; only http and https addresses work.
- Its stored values are in `plugin-data/<id>.json` next to `settings.json`, and the log (all
  plugins) in `plugins.log` there.

## WebAssembly: cliamp's plugins

cliamp's plugins are WebAssembly modules, and AVAOmarchyAMP runs them as they are: copy the
`.wasm` file (named for its id, such as `discord-rpc.wasm`) into the plugins folder, reload, and
turn it on. The manifest is inside the module (a custom section named `cliamp`), and lists its
permissions as cliamp's do. AVAOmarchyAMP has `control`, `http` and `notify`; a plugin that also
asks for others (`keymap`, `ui`, `fs`, `exec`…) still runs, and the Plugins dialog says which of
its parts won't work. Visualizer and provider plugins aren't supported.

To write one, use cliamp's SDK (Go or Rust) and its build tool, and follow cliamp's plugin
documentation: the events, host calls and limits are the same. In short, the module exports
`memory`, `_initialize`, `cliamp_alloc(size) -> ptr` and `cliamp_handle(size) -> ptr << 32 | len`,
and imports `cliamp.call` and `cliamp.read` for host calls. Every message is JSON:
`{"method", "params"}` in, `{"result"}` or `{"error"}` back. Events arrive as their name (only the
ones listed in the manifest's `events`), commands as `command.<name>` with the arguments as a list,
timers as `timer` with `{"id"}`.

`wasm-hello` is the same ABI written by hand in WebAssembly text, so you can read it without
installing a compiler. For a folder plugin like it, `plugin.json` says `"runtime": "wasm"`, gives
the manifest fields, and names the module in `main` (a `.wasm`, or a `.wat` as here).

### What works

| cliamp call | Here |
|---|---|
| `player.get`, `track.get`, `queue.get`, `queue.list` | in cliamp's shape (volume in dB, `status` playing/paused/stopped, `repeat` Off/All/One) |
| `player.next`, `prev`, `play_pause`, `stop`, `toggle_mono` | yes (`control`) |
| `player.set_volume {db}`, `seek {seconds}` (relative), `set_speed {ratio}`, `set_eq_preset {name}` | yes (`control`) |
| `queue.add {path or track}`, `queue.jump {index}` | yes (`control`) |
| `player.set_eq_band`, `set_stream_title`, `queue.remove`, `queue.move`, `ipc.*`, `audio.get` (null) | not here: an error the plugin can handle |
| `ui.message`, `log`, `config`, `time`, `sleep` (≤10 s), `timer.after`, `timer.every`, `timer.cancel` | yes |
| `store.get`, `set`, `delete`, `keys`, `clear` | yes |
| `http.get`, `http.post`, `http.request` (`json` or `body`; `binary` returns the body as base64) | yes (`http`) |
| `notify {title, body}` | yes (`notify`) |
| `crypto.md5`, `sha256`, `hmac_sha256` | yes |

Events are cliamp's: `app.start`, `app.quit`, `track.change`, `track.scrobble`, `playback.state`,
`playback.stop`, `queue.change`, `queue.end`, `player.volume` (`{db}`), `player.mode`
(`{shuffle, repeat}`), and this player's `stream.title`. A track is
`{title, artist, album, path, duration (whole seconds), stream, live, track_number}`.

### Limits

- The module may import only `cliamp.call`, `cliamp.read` and WASI preview 1. WASI has no
  files, directories, sockets, arguments or environment; stdin is empty; what it prints goes to
  its log. Clocks, random numbers and sleeping work.
- 8 MB per module, 64 MB of memory, 8 MB per message, 256 queued events.
- WebAssembly can't be interrupted here, so time is counted in instructions: about 5 seconds' work
  for a handler or timer, 30 seconds' for a command (waiting in host calls is free). Going over
  stops the plugin until it's reloaded.
- A crash (a trap, or the module exiting) discards that instance; the next event starts a fresh
  one, as cliamp does. Five crashes in a row stop it.
- Approval covers the `.wasm` file (or the folder's `plugin.json` and modules): a new build waits
  to be approved again.
