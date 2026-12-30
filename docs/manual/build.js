// The AVAOmarchyAMP user guide, as a Word document: node build.js VERSION OUT.docx
// Pictures come from images/ (made by build.sh through the tests' ManualShots).
const fs = require("fs");
const path = require("path");
const {
  Document, Packer, Paragraph, TextRun, ImageRun, Table, TableRow, TableCell, WidthType, ShadingType, BorderStyle,
  HeadingLevel, AlignmentType, LevelFormat, Footer, Header, PageNumber, PageBreak, Bookmark, InternalHyperlink,
  TabStopType, TabStopPosition,
} = require("docx");

const version = process.argv[2] || "0.1.0";
const out = process.argv[3] || "AVAOmarchyAMP-User-Guide.docx";
const images = path.join(__dirname, "images");
const today = new Date().toLocaleDateString("en-US", { year: "numeric", month: "long", day: "numeric" });

const FONT = "Arial";
const MONO = "Courier New";
const ACCENT = "2F6DB5";
const INK = "1D2330";
const MUTED = "5F6778";
const TEXT_WIDTH = 9360; // 6.5 in of US Letter between 1 in margins

// ───────────── inline text: **bold**, `code`, *italic* ─────────────
function runs(text, base = {}) {
  const parts = [];
  const re = /(\*\*[^*]+\*\*|`[^`]+`|\*[^*]+\*)/g;
  let at = 0, m;
  while ((m = re.exec(text))) {
    if (m.index > at) parts.push(new TextRun({ text: text.slice(at, m.index), ...base }));
    const t = m[0];
    if (t.startsWith("**")) parts.push(new TextRun({ text: t.slice(2, -2), bold: true, ...base }));
    else if (t.startsWith("`")) parts.push(new TextRun({ text: t.slice(1, -1), font: MONO, size: 19, color: "7A3E00", ...base }));
    else parts.push(new TextRun({ text: t.slice(1, -1), italics: true, ...base }));
    at = m.index + t.length;
  }
  if (at < text.length) parts.push(new TextRun({ text: text.slice(at), ...base }));
  return parts;
}

const body = [];
const contents = [];
let chapter = 0;

const P = (text, opts = {}) => body.push(new Paragraph({ children: runs(text), spacing: { after: 120, line: 276 }, ...opts }));
const Note = (text) => body.push(new Paragraph({
  children: runs(text, { color: INK }), spacing: { before: 60, after: 160, line: 276 },
  shading: { type: ShadingType.CLEAR, fill: "EAF1FA", color: "auto" },
  border: { left: { style: BorderStyle.SINGLE, size: 18, color: ACCENT, space: 8 } }, indent: { left: 160, right: 160 },
}));
function H1(text) {
  chapter++;
  const id = `ch${chapter}`;
  contents.push({ id, text: `${chapter}. ${text}` });
  body.push(new Paragraph({ children: [new PageBreak()] }));
  body.push(new Paragraph({ heading: HeadingLevel.HEADING_1, children: [new Bookmark({ id, children: [new TextRun(`${chapter}. ${text}`)] })] }));
}
const H2 = (text) => body.push(new Paragraph({ heading: HeadingLevel.HEADING_2, children: [new TextRun(text)] }));
const H3 = (text) => body.push(new Paragraph({ heading: HeadingLevel.HEADING_3, children: [new TextRun(text)] }));
const Bullets = (items, level = 0) => items.forEach((t) => {
  if (Array.isArray(t)) return Bullets(t, level + 1);
  body.push(new Paragraph({ children: runs(t), numbering: { reference: "bullets", level }, spacing: { after: 60, line: 264 } }));
});
const Steps = (items) => {
  const ref = `steps${body.length}`;
  numberings.push({ reference: ref, levels: [{ level: 0, format: LevelFormat.DECIMAL, text: "%1.", alignment: AlignmentType.LEFT, style: { paragraph: { indent: { left: 540, hanging: 360 } } } }] });
  items.forEach((t) => body.push(new Paragraph({ children: runs(t), numbering: { reference: ref, level: 0 }, spacing: { after: 60, line: 264 } })));
};
const Code = (lines) => {
  lines.forEach((l, i) => body.push(new Paragraph({
    children: [new TextRun({ text: l === "" ? " " : l, font: MONO, size: 18, color: INK })],
    shading: { type: ShadingType.CLEAR, fill: "F1F3F6", color: "auto" },
    spacing: { before: i === 0 ? 80 : 0, after: i === lines.length - 1 ? 160 : 0, line: 240 }, indent: { left: 160, right: 160 },
    keepNext: i < lines.length - 1, keepLines: true,
  })));
};

let figure = 0;
function Img(file, caption, widthIn = 6.5) {
  const full = path.join(images, file);
  const data = fs.readFileSync(full);
  const w = data.readUInt32BE(16), h = data.readUInt32BE(20); // PNG IHDR
  const width = Math.round(widthIn * 96);
  const height = Math.round(width * h / w);
  figure++;
  body.push(new Paragraph({
    alignment: AlignmentType.CENTER, keepNext: true, spacing: { before: 120, after: 60 },
    children: [new ImageRun({ type: "png", data, transformation: { width, height }, altText: { title: caption, description: caption, name: file } })],
  }));
  body.push(new Paragraph({ alignment: AlignmentType.CENTER, spacing: { after: 200 }, children: [new TextRun({ text: `Figure ${figure}. `, bold: true, size: 18, color: MUTED }), ...runs(caption, { size: 18, color: MUTED })] }));
}

function TableOf(headers, rows, widths) {
  const total = widths.reduce((a, b) => a + b, 0);
  const border = { style: BorderStyle.SINGLE, size: 4, color: "C9CED6" };
  const borders = { top: border, bottom: border, left: border, right: border };
  const cell = (text, i, head) => new TableCell({
    borders, width: { size: widths[i], type: WidthType.DXA },
    shading: head ? { type: ShadingType.CLEAR, fill: "DCE7F5", color: "auto" } : undefined,
    margins: { top: 60, bottom: 60, left: 100, right: 100 },
    children: [new Paragraph({ children: runs(text, head ? { bold: true, size: 19 } : { size: 19 }), spacing: { after: 0, line: 252 } })],
  });
  body.push(new Table({
    width: { size: total, type: WidthType.DXA }, columnWidths: widths,
    rows: [new TableRow({ tableHeader: true, children: headers.map((h, i) => cell(h, i, true)) }), ...rows.map((r) => new TableRow({ cantSplit: true, children: r.map((c, i) => cell(c, i, false)) }))],
  }));
  body.push(new Paragraph({ spacing: { after: 120 }, children: [] }));
}

const numberings = [{
  reference: "bullets",
  levels: [0, 1, 2].map((level) => ({
    level, format: LevelFormat.BULLET, text: ["•", "–", "·"][level], alignment: AlignmentType.LEFT,
    style: { paragraph: { indent: { left: 540 + level * 360, hanging: 300 } } },
  })),
}];

// ═════════════════════════════ the guide ═════════════════════════════
// ═════════════════════════════ the guide ═════════════════════════════

H1("About this guide");
P("This guide describes every feature of **AVAOmarchyAMP**, a retro, Winamp-style music player for Windows, macOS and Linux. It plays music files and internet radio, shows a spectrum analyzer as it plays, and has a ten-band equalizer, speed and mono controls, and sixteen themes as well as your desktop's own.");
P("It is for anyone who wants a small, fast player with the feel of Winamp: people who keep their own music files, listeners of internet radio and of cliamp's stations, Omarchy users who want a player that wears their theme, and people who slow down podcasts, audiobooks or a solo they are learning.");
P("Every picture in this guide was taken from the application itself, running the same code you download. The music in them is made up for the pictures (the songs of a band that doesn't exist); the radio pictures show cliamp's real stations and songs.");
TableOf(["Convention", "Meaning"], [
  ["**Tracks ›**", "A button or other control in the window."],
  ["Ctrl+O", "A keyboard shortcut (⌘ on a Mac)."],
  ["Shift+E", "Hold Shift and press E."],
  ["`settings.json`", "Something you type or see: a file, a folder, a web address or a command."],
], [2600, 6760]);

H1("Introduction");
H2("What it does");
P("Drop music on the window and it plays, with the clock, the track's details and a 32-band spectrum analyzer at the top, the controls under them, and the playlist (or the radio) below.");
Img("player.png", "AVAOmarchyAMP playing the third song of an album, in Omarchy's Tokyo Night theme.", 3.9);
Bullets([
  "**Local files**: MP3, Ogg Vorbis, WAV, FLAC, M4A/AAC, Opus, WMA and AIFF, all played by the app itself.",
  "**A visualizer** in sync with what you hear: spectrum bars with falling peaks, an oscilloscope, and twenty-one more, from fire and falling code to a starfield, a spectrogram, VU meters and marching aliens.",
  "**An equalizer**: ten bands at Winamp's frequencies, a preamp, fifteen presets and a live response curve.",
  "**Speed and mono**: 0.25× to 2× with the pitch kept, and stereo folded to mono.",
  "**Your choice of output** (Linux and Windows): speakers, headphones, HDMI or a USB device, switched while the music plays.",
  "**Internet radio**: cliamp's stations, the Omarchy anthem, tens of thousands of stations through Radio Browser, and your own; any stream or playlist address.",
  "**A station's songs**: cliamp's stations list what they play, and you can pick any song and play it, with the station's next songs following.",
  "**Your own music server**: browse a Navidrome (or other Subsonic), Jellyfin or Plex server by artist, album and playlist, and play from it as if the files were on your computer.",
  "**Music from the web**: search YouTube or SoundCloud, or paste a link to a video, a playlist, a channel or a Bandcamp album, and play it, through yt-dlp.",
  "**A control CLI**: `AVAOmarchyAMP next`, `status`, `volume +5` and more control the running player from a terminal, a script or a key binding.",
  "**Themes**: your Omarchy theme, or your computer's light or dark setting, or one of sixteen built-in themes.",
]);
H2("Where it comes from");
P("AVAOmarchyAMP is inspired by **cliamp**, Bjarne Øverli's music player for the terminal, which Omarchy ships, and by Winamp before it: the same keys (Z, X, C, V and B for previous, play, pause, stop and next), the same equalizer frequencies, the same LED-style bars. It brings that to a native window that runs on Windows, macOS and Linux, on Intel/AMD and ARM computers.");
H2("Four ideas behind it");
Bullets([
  "**What you see is what you hear.** The visualizer shows the sound coming out of the speakers now, not what was decoded a quarter of a second ago, so the bars land on the beat.",
  "**It never stops for the network.** Radio and web files are fetched on their own thread with seconds of audio in hand; a slow connection buffers, a dropped one reconnects.",
  "**Nothing to install.** The app is one file with everything it needs, its own audio output and FFmpeg decoders included.",
  "**It fits in.** On Omarchy it wears the desktop's theme and changes with it; elsewhere it follows the computer's light or dark setting, unless you choose a theme.",
]);

H1("Getting started");
H2("Running it");
P("Builds for each system are a single file with the .NET runtime inside: nothing else needs installing.");
TableOf(["System", "Build", "To run"], [
  ["Windows (x64, ARM64)", "`win-x64`, `win-arm64`", "Run `AVAOmarchyAMP.exe`."],
  ["macOS (Apple silicon, Intel)", "`osx-arm64`, `osx-x64`", "Open `AVAOmarchyAMP.app` (drag it to Applications if you like). The first time, see the note below."],
  ["Linux (x64, ARM64)", "`linux-x64`, `linux-arm64`", "Run `./AVAOmarchyAMP`. To have it in the app launcher with its icon, run `./AVAOmarchyAMP install-desktop` once."],
], [2400, 2600, 4360]);
Note("On macOS the first time: the app isn't signed with an Apple developer ID, so macOS won't open it (\u201cApple could not verify AVAOmarchyAMP is free of malware\u201d). Choose **Done**, open **System Settings › Privacy & Security**, scroll down to the note about AVAOmarchyAMP and click **Open Anyway** (and **Open Anyway** again, with your password). After that it opens like any other app.");
Note("If macOS says instead that the app \u201cis damaged and can't be opened\u201d, it isn't damaged. Open Terminal in the folder the app is in, clear the download mark once with the command below, then open it as usual.");
Code(["xattr -dr com.apple.quarantine AVAOmarchyAMP.app"]);
P("To run it from a copy of the source you need the .NET 10 SDK: `dotnet run --project src/OmarchyAmp.Avalonia`. Chapter 18 shows how to make the single-file builds.");
H2("The window");
P("The window opens with an empty playlist and a hint.");
Img("start.png", "AVAOmarchyAMP when it starts: nothing to play yet.", 3.9);
P("It has four parts, top to bottom:");
Bullets([
  "**The player**: the clock and state on the left, the visualizer on the right; the track's name and details; the seek bar; the transport buttons, volume and the **Open** button; and a row of switches: **Shuffle**, **Repeat**, **EQ**, **Mono** and the speed.",
  "**The equalizer**, when it is shown (chapter 6).",
  "**The Playlist, Radio, Library and Web tabs**, which share the space below.",
  "**The bottom bar**: what just happened on the left, and on the right the playlist's **+ Files**, **+ Folder** and **Clear** buttons, and the **Output** (not on macOS), **Plugins** and **Theme** buttons.",
]);
Note("Tiling desktops such as Omarchy's Hyprland can make the window short. Then the window scrolls, and the playlist or the radio keeps a usable height.");
H2("Adding music");
Bullets([
  "Drag files or folders from your file manager onto the window.",
  "Press **+ Files** (or Ctrl+O, or the folder button by the volume) to choose files, or **+ Folder** to add a whole folder and everything in it.",
  "Give files, folders, playlists or web addresses when you start it: `AVAOmarchyAMP ~/Music/Album` starts playing at once.",
  "M3U and PLS playlists are opened and their entries added; web addresses in them are added as streams.",
]);

H1("Playing music");
H2("The controls");
Img("player-panel.png", "The player: clock, visualizer, track details, seek bar, transport, volume, and the row of switches (here with Mono on and 1.25× speed).", 3.9);
TableOf(["Control", "What it does"], [
  ["Clock", "The time played. Click it to show the time left instead (shown with a minus sign)."],
  ["State", "PLAYING, PAUSED, IDLE, BUFFERING, CONNECTING or LIVE."],
  ["Track name and details", "The playlist number and name; then the format, sample rate and channels (or, on the radio, the station and its bit rate)."],
  ["Seek bar", "Drag to move through the track. Off for live radio, which can't be wound."],
  ["Transport buttons", "Previous, play, pause, stop and next. Previous goes to the start of the track first if it's more than three seconds in."],
  ["Volume", "The slider by the transport buttons."],
  ["Open (folder)", "Add files, as + Files does."],
  ["**Shuffle**", "Play the playlist in a random order."],
  ["**Repeat**", "Off, all (start again after the last track) or one (play the same track again)."],
  ["**EQ**", "Show or hide the equalizer."],
  ["**Mono**", "Fold stereo into mono (chapter 7)."],
  ["**−** 1.00× **+**", "The speed (chapter 7)."],
], [2600, 6760]);
H2("The playlist");
P("The **Playlist** tab lists what's queued, numbered, with each track's length once it's known. The track playing is picked out in the accent colour.");
Bullets([
  "Double-click a track, or select it and press Enter, to play it.",
  "Press Delete to remove the selected track; **Clear** empties the playlist.",
  "When a track ends the next one plays, following Shuffle and Repeat.",
]);
H2("Formats");
TableOf(["Format", "Played by"], [
  ["MP3, Ogg Vorbis, WAV", "The app itself, on every system."],
  ["FLAC, M4A/AAC/ALAC, Opus, WMA, AIFF", "The FFmpeg built into the app, on every system. Nothing to install."],
], [3600, 5760]);
Note("A file in a rare codec that the built-in FFmpeg leaves out still plays if `ffmpeg` is installed: the app hands it over by itself.");

H1("The visualizer");
P("The visualizer shows the sound as you hear it. Click it, or press V, to step to the next one; right-click it to choose from the list. The one you pick is remembered.");
Bullets([
  "**Bars**: 32 bands from the bass on the left to the treble on the right, each a column of LED segments in the theme's green, then amber, then red as it gets louder, with a cap that marks the peak and falls slowly.",
  "**Scope**: the waveform itself, like an oscilloscope.",
  "**Off**: nothing, for a quieter window.",
]);
Img("scope.png", "The visualizer as a scope.", 3.9);
P("Nine more draw the music in other ways. Several, like cliamp's, have their own motion: the fire rises and cools, the code keeps falling, and the beat (a jump in the bass) sets off a ring, a heartbeat or a firework.");
TableOf(["Visualizer", "What it shows"], [
  ["**Mirror**", "The bars mirrored above and below the centre line."],
  ["**Columns**", "Many thin columns, smoothly between the bands, each with a peak that hangs and then falls."],
  ["**Flame**", "Fire: each column's band feeds the flames, which rise, spread and cool."],
  ["**Matrix**", "Falling code, more and faster where the music is loud, a trickle when it's quiet."],
  ["**Retro**", "Synthwave: a striped sun swelling with the bass, the spectrum as mountains, and a grid rolling towards you faster as the music gets busier."],
  ["**Pulse**", "A disc breathing with the bass, spokes for the spectrum, and a ring sent out on every beat."],
  ["**Heartbeat**", "A heart monitor: the trace sweeps across, flat in silence, with a heartbeat for every beat of the music."],
  ["**Fireworks**", "A burst on every beat, its sparks falling and fading."],
  ["**Nightrider**", "K.I.T.T.'s scanner: bars bloom from the centre, red cooling to amber, green and white at the edges, and a glow sweeps from side to side when the music stops. It is after HANCORE\u2019s nightrider plugin for cliamp."],
], [1900, 7460]);
P("Twelve more are at their best in a window of their own (see below), though all of them work in the player too.");
TableOf(["Visualizer", "What it shows"], [
  ["**Starfield**", "Flying through stars, faster as the music gets busier, with a jump to warp on a hard beat."],
  ["**Spectrogram**", "The last few seconds as a heat map: time from left to right, bass at the bottom and treble at the top."],
  ["**Terrain**", "The spectrum as ridges rolling towards you, near ones hiding those behind."],
  ["**Tunnel**", "Rings rushing past, each bent into the shape of the sound when it set out."],
  ["**Meters**", "Two analogue VU meters for the left and right speakers, with a needle's swing and a lamp that lights in the red. With Mono on, they agree."],
  ["**Kaleidoscope**", "Turning flowers whose petals are the spectrum and the waveform."],
  ["**Plasma**", "Slow waves of colour through each other, swelling with the bass."],
  ["**Lava**", "A lava lamp: wax rising, sinking and running together, warmed by the bass."],
  ["**Skyline**", "A city at night, its windows lit from the ground up by the spectrum, with beacons flashing on the beat."],
  ["**Particles**", "A swirling cloud that the bass blows outwards."],
  ["**Rain**", "Rain on water: a drizzle in the quiet, a downpour when it's loud, and a heavy drop on the beat."],
  ["**Invaders**", "Rows of pixel aliens marching to the beat, and a ship that fires on it."],
], [1900, 7460]);
Img("visualizers.png", "The other visualizers, playing the same song.", 6.2);
P("Every visualizer is drawn from the frames leaving the speakers, a quarter of a second behind the decoder, so they move with the music. They follow the equalizer, speed and mono too: what you see has been through them.");
H2("Visualizers in their own windows");
P("Press P, or right-click the visualizer and choose **Pop out in its own window**, for a window you can make as large as you like. **Pop out another** in the same menu opens any of the others, and up to eight can be open at once, each showing its own.");
Img("popout.png", "Retro in a window of its own.", 5);
Img("visualizers-large.png", "The newest twelve, popped out.", 6.2);
Bullets([
  "In such a window, V steps to the next visualizer and a right-click lists them. F, F11 or a double-click fills the screen, and Esc leaves full screen, or closes the window.",
  "The player's other keys work there too: Space, the volume, next and previous.",
  "Shift+P closes all the visualizer windows. Closing the player closes them as well, and Ctrl+Q does that from any of its windows.",
  "On Omarchy they tile like any other window, and Super+W on the player closes everything.",
]);

H1("The equalizer");
P("Press **EQ** (or E) to show the equalizer under the player.");
Img("equalizer-panel.png", "The equalizer on the Rock preset: the response curve above the preamp and ten band sliders.", 3.9);
Bullets([
  "**ON** switches the equalizer in or out without losing its settings.",
  "**The presets** list: Flat, Rock, Pop, Jazz, Classical, Bass Boost and others, fifteen in all. Shift+E moves to the next preset. Moving a slider yourself makes it **Custom**.",
  "**PRE**, the preamp, raises or lowers everything; lower it a little when boosting bands a lot.",
  "**The ten bands**, at 60, 170, 310 and 600 Hz and 1, 3, 6, 12, 14 and 16 kHz, each from −12 to +12 dB. Double-click a slider to put it back to 0.",
  "**The curve** above them shows the combined effect across the whole range of hearing.",
  "**Reset** puts everything back to flat.",
]);
P("Changes are heard within about a quarter of a second. A soft limiter keeps big boosts from crackling, and the equalizer's settings are remembered.");

H1("Speed, mono and output");
H2("Speed");
P("Play anything from a quarter of its speed to twice its speed, with its pitch kept, so voices don't sound like chipmunks: speed up a podcast or an audiobook, or slow down a solo to learn it.");
Bullets([
  "**−** and **+** (or [ and ]) step through common speeds: 0.25×, 0.5×, 0.75×, 0.8×, 0.9×, 1×, 1.1×, 1.2×, 1.25×, 1.5×, 1.75× and 2×.",
  "The mouse wheel over the readout changes it by 0.05.",
  "Clicking the readout, or \\, goes back to 1×.",
]);
P("The clock and seek bar keep the track's own time, so a four-minute song at 2× still shows 4:00 at its end. Live radio always plays at 1×: a station can't be played faster than it sends.");
H2("Mono");
P("**Mono** (or M) folds the left and right channels together, for one earbud, a single speaker, or old recordings panned hard to one side. The track details still name the file's own channels.");
H2("Output device");
P("On Linux and Windows the **Output** button (bottom right, beside Plugins) says where the sound goes. Press it for a menu of the outputs plugged in now: speakers, headphones, HDMI to a screen or TV, a USB or Bluetooth device. Pick one and the sound moves there without stopping; the one in use is ticked.");
Bullets([
  "**Default (the computer's choice)** plays through the output your computer is set to. On Linux it follows when you change that (in Omarchy's audio mixer, say). On Windows, changing it in the sound settings may leave the player on the old output while that is still connected: pick the new one from this menu, or restart the player.",
  "The menu is read each time it opens, so headphones plugged in a moment ago are already listed.",
  "Your choice is remembered. If it isn't plugged in when the player starts, the sound goes to the default for now, and back to your choice the next time it's there. If the output goes while a song plays (headphones unplugged, or the computer slept), the sound moves to the default and carries on; with no output at all the player shows NO OUTPUT and waits where it was.",
]);
Note("On macOS there is no Output button: the sound goes wherever System Settings › Sound sends it, so choose the output there.");

H1("Internet radio");
P("The **Radio** tab lists stations to play. Double-click one, or select it and press Enter, to tune in.");
Img("radio.png", "The Radio tab: the Omarchy anthem and cliamp's stations, Synthwave selected.", 3.9);
H2("The stations");
TableOf(["Tag", "Stations"], [
  ["Omarchy", "The Omarchy anthem, which Omarchy's own cliamp plays when it first starts."],
  ["cliamp", "cliamp's stations at radio.cliamp.stream: Lofi, Meditative, Synthwave, EDM, Omarchy, Chiptunes, Amiga and the NCS channels. The list is refreshed from cliamp each time the app starts, and the built-in copy is used when it can't be reached."],
  ["mine", "Stations you have saved."],
  ["online", "Stations found on Radio Browser with Search online."],
], [1800, 7560]);
P("Each row shows the station's genre and description. The station playing is picked out in the accent colour, and Z and B move to the previous and next station.");
H2("Finding stations");
Bullets([
  "Type in the box at the top to filter the list by name, genre or description.",
  "Press **Search online** (or Enter in the box) to search **Radio Browser**, a free directory of tens of thousands of stations, by name. The results are added under your list.",
]);
H2("On a network that doesn't allow SSL");
P("Some work networks block or replace secure (SSL) connections, and the search then fails. **No SSL**, beside **Search online**, makes the Radio tab do without: it searches Radio Browser over plain HTTP and lists only stations whose streams need no SSL. That hides cliamp's stations and the Omarchy anthem, and any of your own that need it, until you turn it off. Your choice is remembered.");
Note("Without SSL, the network can read what you search for and play. The other tabs aren't affected: a music server or a web page with an https address still uses SSL. If your workplace blocks radio as such, this doesn't change its rules: ask first.");
H2("Any station or stream");
P("Paste a stream's address, or an `.m3u` or `.pls` playlist's, into the address box below the list (Ctrl+L goes there) and press **Play**. Give it a name and press **Save** to keep it among your stations; **Remove** deletes one of yours. **+ Playlist** adds the selected station to the playlist instead.");
H2("While a station plays");
Bullets([
  "The state shows LIVE, and the details show the station's name and bit rate.",
  "The song playing, when the station says, appears as the title.",
  "A station that drops is reconnected by itself, up to three times, waiting a little longer each time. One that goes quiet counts as dropped: 15 seconds with no sound after it answers, or 20 seconds of silence once playing.",
  "Seeking and speed are off: a live station can't be wound or hurried.",
]);
Note("Every station plays without installing anything: MP3 by the app itself, AAC, Ogg, Opus and HLS by its built-in FFmpeg. AAC stations show their song titles too.");

H1("A station's songs");
P("cliamp's stations publish the list of songs they play. Press **Tracks ›** on a station, or select it and press →, to see them, and pick any one to play.");
Img("tracks.png", "The Meditative station's 25 songs, the third one playing.", 3.9);
Bullets([
  "Each song shows its number, artist and title, and its album and how many times the station has played it.",
  "The box at the top filters the songs by artist, title or album.",
  "Double-click a song, or select it and press Enter (or **Play**), to play it. The station's next songs follow, as on an album; Shuffle and Repeat work as on the playlist, and Previous and Next move through the station's list.",
  "**+ Playlist** adds the selected song to your playlist; **Add all** adds every song listed (only the ones the filter shows, if you've filtered).",
  "**← Stations**, Backspace or ← goes back to the stations, with your filter as it was.",
]);
P("A station's songs play as files, not as a live stream: they have a length, the seek bar works, and so does the speed.");

H1("Files and streams on the web");
P("Any web address can go in the playlist or the radio's address box. The app looks at what the server sends:");
TableOf(["The server sends", "It plays as"], [
  ["A file with a known size (an MP3 or Ogg on a web server, a cliamp station's song, the Omarchy anthem)", "A file: its length, the seek bar and the speed all work. It's fetched in pieces as it plays, so it starts at once and never downloads more than it needs."],
  ["A stream with no end (a radio station)", "Live radio, at 1×."],
  ["An M3U or PLS playlist", "Its first entry."],
  ["An HLS stream (`.m3u8`)", "Live, through the built-in FFmpeg."],
  ["A web page (YouTube, SoundCloud, Bandcamp…)", "The page's audio, found by yt-dlp (chapter 12)."],
], [4200, 5160]);

H1("Your music server");
P("The **Library** tab plays the music on your own server: **Navidrome** (or any other Subsonic server, such as Gonic, Airsonic or Ampache), **Jellyfin** or **Plex**, the same three that cliamp supports. Sign in once and the app remembers the server.");
Img("library.png", "An album on a Navidrome server, its third song playing; the rest of the album follows it.", 3.9);
H2("Adding a server");
P("Press **+ Server** (or **+ Add a server** while there is none) and fill in the form:");
Img("server-signin.png", "Signing in to a Navidrome server.", 3.6);
TableOf(["Field", "What to put"], [
  ["**Kind**", "Navidrome, Jellyfin or Plex. Choose Navidrome for any Subsonic server."],
  ["**Address**", "The address you open the server at in a browser, such as `http://music.local:4533` (Navidrome), `http://media.local:8096` (Jellyfin) or `http://plex.local:32400` (Plex). `http://` is added if you leave it out."],
  ["**User** and **Password**", "Your account on the server (Navidrome and Jellyfin)."],
  ["**Token**", "Plex only: your X-Plex-Token (see below)."],
  ["**Name**", "How the server is listed. Leave it empty to use the address."],
], [2600, 6760]);
P("**Sign in** checks the details with the server and adds it, or says what went wrong: a wrong password, an address that doesn't answer, or a server of another kind. Signing in again with the same name replaces the old sign-in.");
Note("No password is saved. Navidrome is given a token made from the password and a random salt, which is how Subsonic apps sign in; Jellyfin gives the app its own access token. Plex's token is saved as you paste it. All of them are kept in `settings.json` (chapter 16), so treat that file as private.");
H3("Finding your Plex token");
Img("server-signin-plex.png", "Signing in to Plex with a token instead of a password.", 3.6);
Steps([
  "Open Plex in a web browser and sign in.",
  "Pick any track, open its **⋯** menu and choose **Get Info**, then **View XML**.",
  "The page that opens has `X-Plex-Token=` at the end of its address. Copy what follows it and paste it into **Token**.",
]);
H2("Browsing");
P("A server opens at its top level: **Artists**, **Albums** and **Playlists**. Double-click a row (or press Enter or →) to open it: an artist shows their albums, and an album or playlist its tracks, with their lengths and formats.");
Img("library-albums.png", "Every album on the server, with its artist, year and number of tracks.", 3.9);
Bullets([
  "**← Back** (or Backspace or ←) goes up a level, to the row you opened, with your filter as you left it.",
  "The line beside it says where you are, such as **Artists › Harbour Lights › Neon Coast**.",
  "Type in **Filter this list** to narrow what's shown, by name, artist or album.",
  "**Refresh** (or F5) asks the server again; the dropdown switches between servers, and **Remove** forgets one.",
]);
H2("Playing");
Bullets([
  "Double-click a track (or select it and press **Open / Play**) to play it. The tracks after it follow, as on an album; Next and Previous move through them, following Shuffle and Repeat.",
  "**+ Playlist** adds the selected track to the playlist; with an album or playlist selected, it adds all of its tracks. **Add all** adds every track listed.",
  "The title line shows the album or playlist before the track's name, and the track details show its format, such as FLAC or MP3.",
]);
P("Tracks play as the original files, not converted: the seek bar and the speed work, and they are fetched in pieces as they play (chapter 10). Every format plays, as files on your computer do.");

H1("Music from the web");
P("The **Web** tab plays music from YouTube, SoundCloud, Bandcamp and the many other sites that **yt-dlp** can read, as cliamp does. Search for words, or paste a link: a video, a playlist, a channel, a SoundCloud set or a Bandcamp album.");
Img("web.png", "A YouTube search: a full album as a playlist at the top, then videos, one of them a live radio stream.", 3.9);
H2("Installing yt-dlp");
P("yt-dlp is a free program that the app runs to read the sites. It isn't built in, because the sites change often and yt-dlp is updated to keep up. Until it is installed, the tab says how to get it:");
TableOf(["System", "To install it"], [
  ["Omarchy and Arch Linux", "`sudo pacman -S yt-dlp`"],
  ["Other Linux", "Your package manager, or `pipx install yt-dlp`"],
  ["macOS", "`brew install yt-dlp`"],
  ["Windows", "`winget install yt-dlp.yt-dlp`"],
], [3000, 6360]);
P("The app plays the audio itself, so yt-dlp is all that's needed. There's no need to restart the app: search again once it is installed.");
Note("When a site stops working, update yt-dlp first (`yt-dlp -U`, or your package manager): it is usually fixed within days.");
H2("Searching and links");
Bullets([
  "Choose **YouTube** or **SoundCloud** in the dropdown, type in the box and press Enter (or **Search**). The first 30 results are listed with their channel or artist and their length; a live stream says LIVE.",
  "Paste a link instead and press Enter to list what it holds, from any site yt-dlp knows. `https://` can be left off.",
  "A YouTube or SoundCloud address typed in the Radio tab's address box (chapter 8) opens here too.",
  "Playlists and albums are listed in bold with **›**. Double-click one (or press Enter or →) to open it, and **← Back** (or Backspace or ←) to return to the results. A channel opens as its Videos and Shorts.",
  "**Filter this list** narrows what's shown; **F5** asks again.",
]);
Img("web-playlist.png", "A playlist opened from the search, its second track playing.", 3.9);
H2("Playing");
Bullets([
  "Double-click a track (or press **Open / Play**) to play it; the tracks after it follow, as on an album, with Next, Previous, Shuffle and Repeat.",
  "**+ Playlist** adds the selected track, or all the tracks of the selected playlist, to the playlist; **Add all** adds every track listed. They stay there as links, so a saved playlist plays them another day.",
  "Each track takes a second or two to start while yt-dlp finds its audio. After that the seek bar and the speed work as for a file, and live streams play live.",
]);
P("The app only plays what anyone can play in a browser. It doesn't sign in to the sites. To keep a track for when you're offline, download it (chapter 13).");

H1("Downloads: music without the internet");
P("Tracks from your music server, a station's song list or the Web tab can be saved to a folder on your computer. They then play from there, with no internet needed, and they are listed in the Library tab under **Downloads**.");
H2("Downloading");
Steps([
  "Add the tracks to the playlist: **+ Playlist** or **Add all** in the Library, Web or Radio tab.",
  "Select them in the playlist (Ctrl-click or Shift-click selects several) and press **Download** under the playlist, or right-click and choose **Download**. **Download all** saves the whole playlist.",
  "In a station's song list (**Tracks ›** in the Radio tab) there's no need for the playlist: select the songs, right-click them and choose **Download**. **Download all listed** saves every song the list shows, so a filter narrows it.",
  "Each row shows how it's going: **↓** waiting, **↓42%** downloading, **✓** saved, **✗** failed (point at it to see why). The status line says when each one is done.",
]);
Img("downloads-playlist.png", "Downloading: two tracks saved (✓), one on its way (↓63%) and one waiting (↓).", 3.9);
P("Two tracks download at a time; the rest wait their turn. A track that's already saved isn't downloaded again.");
P("**Download to…**, in both right-click menus, asks for a folder and saves just those tracks there, for a USB stick or another player, say. The app itself plays saved copies only from the downloads folder, so to play these from their files, open that folder in the app (or make it the downloads folder).");
H2("What is saved");
Bullets([
  "A station's song is saved exactly as the station keeps it, with whatever title, artist, album and cover are in the file.",
  "A track on a music server is saved exactly as the server keeps it: a FLAC stays FLAC, an MP3 stays MP3.",
  "A track from YouTube, SoundCloud and the like is saved as yt-dlp's best audio, not converted (usually Opus or AAC), with its title and artist written into the file when `ffmpeg` is installed (the app plays it either way).",
  "Files are named **Artist/Album/01 Artist - Title** (or **Artist/Artist - Title** without an album), so other players and file managers find them too. For a web track with no artist, an \"Artist - Title\" name is split, or the channel is used as the artist.",
  "Radio stations can't be downloaded: a live stream has no end. Files already on your computer don't need to be.",
]);
H2("Playing them offline");
P("Once a track is downloaded, the app plays the saved file whenever you play that track, from the playlist or from the server's or Web tab's lists, even while you're online. The status line says so.");
P("The Library tab's dropdown always lists **Downloads** first. It browses like a server, by **Artists**, **Albums** and **All tracks**, but reads only the folder, so it works with no network at all. Music you copy into the folder yourself is listed too, from its folder and file names.");
Img("downloads.png", "The Library tab's Downloads: an album from the server, and two tracks from the web.", 3.9);
H2("The downloads folder");
P("Downloads go to **Music/AVAOmarchyAMP** in your home folder. To choose another, pick **Downloads** in the Library tab and press **Folder…**, or right-click the playlist and choose **Downloads folder…**. What's already downloaded stays where it is; the Library then shows the new folder.");
Note("The folder holds a small index, `.avaomarchyamp-downloads.json`, which remembers which track each file came from. No passwords or sign-in tokens are written in it. Delete a file to remove a download; delete the whole folder to remove them all.");

H1("Themes");
P("The **Theme** button at the bottom right opens a picker with every theme drawn in its own colours. Click one to try it on the whole app at once; **OK** (or a double-click) keeps it, and **Cancel** (or Escape) puts back the one you had. T steps to the next theme without the picker.");
Img("theme-picker.png", "The theme picker: System first, then the dark themes and the light ones.", 3.9);
H2("System");
P("**System**, the theme it starts with, follows the computer:");
Bullets([
  "**On Omarchy** it wears the desktop's current theme, read from `~/.local/state/omarchy/current/theme/colors.toml`, and changes with it within two seconds when you switch theme.",
  "**On Windows and macOS**, which only say whether they are set to light or dark, it uses the built-in Light or Dark to match, and changes when the computer does.",
  "**On other Linux desktops** it asks the desktop's settings portal, then GNOME, whether you prefer light or dark. Where nothing says, it is dark.",
]);
H2("The built-in themes");
P("Ten dark themes (Dark, Nord, Dracula, Solarized Dark, Monokai, Gruvbox Dark, One Dark, Tokyo Night, Catppuccin Mocha and High Contrast Dark) and six light ones (Light, Solarized Light, Gruvbox Light, Catppuccin Latte, Sepia and High Contrast Light). They are the same themes as AVAERD's and the other AVA applications'. A chosen theme stays as it is whatever the desktop does, and is remembered.");
Img("theme-catppuccin-latte.png", "Catppuccin Latte.", 3.0);
Img("theme-nord.png", "Nord.", 3.0);
Img("theme-gruvbox-light.png", "Gruvbox Light.", 3.0);
Img("theme-high-contrast-dark.png", "High Contrast Dark.", 3.0);
P("Every theme is checked for contrast: text, dim text and the accent are readable on every background the player uses.");

H1("Keys and mouse");
H2("Keys");
TableOf(["Key", "Action"], [
  ["Space", "Play or pause."],
  ["Z, X, C, Shift+V, B", "Previous, play, pause, stop, next (Winamp's keys)."],
  ["← / →", "Back or forward 5 seconds (with Shift, 30 seconds)."],
  ["+ / −, Ctrl+↑ / Ctrl+↓", "Volume up or down."],
  ["S", "Shuffle on or off."],
  ["R", "Repeat: off, all, one."],
  ["M", "Mono on or off."],
  ["[ / ] / \\", "Slower, faster, back to 1×."],
  ["V", "The next visualizer (right-click it to choose)."],
  ["P / Shift+P", "Pop the visualizer out into its own window / close all of those."],
  ["F or F11, Esc in a visualizer window", "Full screen; leave full screen, or close the window."],
  ["Ctrl+Q", "Quit, closing the visualizer windows too."],
  ["T", "Next theme."],
  ["E / Shift+E", "Show or hide the equalizer / next preset."],
  ["Enter", "Play the selected track, station or song."],
  ["Delete", "Remove the selected track from the playlist."],
  ["Ctrl+O", "Add files."],
  ["Ctrl+L", "Type a stream address (the Radio tab)."],
  ["→ on a station", "Its songs."],
  ["Backspace or ← in a station's songs", "Back to the stations."],
  ["Enter or → in the library", "Open the selected artist, album or playlist, or play the selected track."],
  ["Backspace or ← in the library", "Up a level."],
  ["F5 in the library", "Ask the server again."],
  ["Enter in the Web tab's box", "Search, or list the pasted link."],
  ["Enter or → in the Web tab", "Open the selected playlist, or play the selected track."],
  ["Backspace or ← in the Web tab", "Back to the previous list."],
], [3400, 5960]);
Note("Single keys do nothing while you type in a box (the filter or an address), so typing a station's name doesn't switch on Shuffle. Ctrl shortcuts still work.");
H2("Mouse");
TableOf(["Action", "Result"], [
  ["Double-click a track, station or song", "Play it."],
  ["Double-click an artist, album or playlist", "Open it (the Library and Web tabs)."],
  ["Click the clock", "Time played or time left."],
  ["Click the visualizer", "The next visualizer; right-click for the list."],
  ["Double-click an equalizer slider", "Put it back to 0."],
  ["Mouse wheel over the speed", "Change it by 0.05."],
  ["Click the speed", "Back to 1×."],
  ["Drop files or folders on the window", "Add them to the playlist."],
], [3800, 5560]);

H1("Settings and the command line");
H2("What it remembers");
P("The volume, mono, the speed, the output, the visualizer mode, whether the equalizer is shown and its settings, the open tab, the theme, your stations, your music servers, the downloads folder, the Web tab's site and which plugins are on (with their settings) are saved a second after you change them, and when the app closes, in `settings.json`:");
TableOf(["System", "Folder"], [
  ["Linux and macOS", "`~/.config/AVAOmarchyAMP`"],
  ["Windows", "`%APPDATA%\\AVAOmarchyAMP`"],
], [3000, 6360]);
H2("The command line");
TableOf(["Command", "What it does"], [
  ["`AVAOmarchyAMP`", "Start with an empty playlist."],
  ["`AVAOmarchyAMP FILES…`", "Add files, folders, M3U or PLS playlists or web addresses to the playlist and play the first. If the player is already running, they go to it instead of opening a second window."],
  ["`AVAOmarchyAMP COMMAND`", "Control the running player (below)."],
], [3400, 5960]);
H2("Controlling it from a terminal");
P("Like cliamp, the app can be controlled from a terminal, a script or a key binding while it plays. The same program does it: give it a command instead of files, and it tells the running player and prints the answer.");
Code([
  "$ AVAOmarchyAMP status",
  "\u25BA Playing  1:32 / 3:41  Harbour Lights - Night Drive",
  "  FLAC · 44.1 kHz · stereo  ·  track 3 of 8",
  "  volume 72%  speed 1.00×  shuffle off  repeat all  mono off  eq Rock",
  "$ AVAOmarchyAMP volume +5",
  "Volume 77%",
]);
TableOf(["Command", "What it does"], [
  ["`play [N]`, `pause`, `toggle`, `stop`", "Play (with N, the playlist's track N), pause or resume, either, or stop."],
  ["`next`, `prev`", "The next or previous track, or station."],
  ["`status`", "What's playing, from where, how far in, and the switches."],
  ["`volume 70`, `volume +5`, `volume -5`", "Set the volume in percent, or change it."],
  ["`seek 1:30`, `seek +10`, `seek -10`", "Go to a time, or move by seconds."],
  ["`speed 1.25`, `speed reset`", "The speed, 0.25 to 2."],
  ["`shuffle`, `mono` [on, off, toggle]", "Switch them; with nothing, toggle."],
  ["`repeat` [off, all, one, cycle]", "Repeat; with nothing, the next setting."],
  ["`eq Rock`, `eq off`, `eq list`", "Choose an equalizer preset, switch it off or on, or list the presets."],
  ["`theme Nord`, `theme next`, `theme list`", "Choose a theme, or list them."],
  ["`vis NAME`, `vis next`, `vis list`", "The visualizer: `bars`, `scope`, `mirror`, `columns`, `flame`, `matrix`, `retro`, `pulse`, `heartbeat`, `fireworks`, `nightrider`, `starfield`, `spectrogram`, `terrain`, `tunnel`, `meters`, `kaleidoscope`, `plasma`, `lava`, `skyline`, `particles`, `rain`, `invaders` or `off`."],
  ["`vis popout [NAME]`, `vis close`", "Open a visualizer in its own window, or close all of those."],
  ["`quit`", "Close the player and its visualizer windows."],
  ["`queue PATHS…`, `open PATHS…`", "Add files, folders or addresses to the playlist; `open` also plays the first now."],
  ["`clear`, `playlist`", "Empty the playlist, or list it with the playing track (and downloaded ones) marked."],
  ["`download [N…]`, `download all`", "Download the playlist's tracks N…, all of them, or with nothing the playing one (chapter 13)."],
  ["`download folder [PATH]`", "Where downloads go, or set it."],
  ["`plugins` …", "List, turn on, set up and run plugins (chapter 17)."],
  ["`help`, `version`", "The list of commands, or the version."],
  ["`install-desktop`, `uninstall-desktop`", "Linux: add the player to the app launcher with its icon (a desktop entry in `~/.local/share/applications`), or take it out. Run `install-desktop` again after moving the player. It works without a player running."],
], [3800, 5560]);
P("On macOS the program is inside the app, so a command there is `AVAOmarchyAMP.app/Contents/MacOS/AVAOmarchyAMP status`.");
P("Add `--json` to any command for the player's answer as JSON, for scripts. The program ends with 0 when it's done, 1 when the player refuses (the reason is printed), 2 for a mistake in the command, and 3 when no player is running.");
P("A key binding on Omarchy's Hyprland, for example, in `~/.config/hypr/bindings.conf`:");
Code(["bind = , XF86AudioPlay, exec, AVAOmarchyAMP toggle", "bind = , XF86AudioNext, exec, AVAOmarchyAMP next"]);
Note("The player listens on `player.sock` beside `settings.json`, which only your account can open: one line of JSON in (`{\"version\":1,\"command\":\"next\",\"args\":[]}`) and one out, so other programs can use it too. On Windows (10 or later) the answer is printed after the prompt comes back, because the app isn't a console program.");

H1("Plugins");
P("Plugins are small programs that react to what the player does. One can show a message when a track starts, scrobble what you play to ListenBrainz, post each track to a web address, or fade the music out on a sleep timer. They are written in Lua, or are cliamp\u2019s WebAssembly plugins, which run here unchanged. Five examples come with the app, in its `plugins` folder; anyone can write more.");
H2("Turning one on");
P("Plugins live in a `plugins` folder beside `settings.json` (chapter 16), one folder each, or for cliamp\u2019s plugins one `.wasm` file each. Copy a plugin there, then press **Plugins** (bottom right, beside Theme).");
Img("plugins.png", "The Plugins dialog: Hello and ListenBrainz are on, and ListenBrainz's token is filled in.", 5.2);
Bullets([
  "**The list** shows each plugin and whether it is running. Tick one to turn it on, untick it to turn it off.",
  "**On the right**: what the plugin does, what it is allowed to do, its settings, and the last lines of its log, which is where its errors appear.",
  "**Open folder** opens the plugins folder. **Reload** looks in it again (for a plugin you've just copied in) and restarts the ones that are on.",
]);
P("A setting is saved when you leave its box or press Enter; the plugin restarts to read it. A secret setting, such as a token, shows as dots.");
H2("What a plugin may do");
P("Every plugin can see what's playing, show messages in the bottom bar, keep its own notes and use timers. Anything more must be asked for in its `plugin.json`, and is shown in the dialog before you turn it on:");
TableOf(["Permission", "Lets it"], [
  ["`control`", "Play, pause, skip, change the volume, the playlist and the other settings, as the commands in chapter 16 do."],
  ["`http`", "Use the internet: send to and read from web addresses."],
  ["`notify`", "Show desktop notifications."],
], [2400, 6960]);
P("A cliamp plugin may also ask for permissions this player doesn\u2019t have, such as key bindings or files. It still runs, and the dialog lists what won\u2019t work. cliamp\u2019s visualizer and music-source plugins aren\u2019t supported.");
P("Turning a plugin on approves it as it is at that moment. If any of its files change afterwards, it doesn't run until you turn it on again, so an update can't quietly gain new behaviour.");
Note("Plugins run in a sandbox: they can't open files, start programs or load other code, and reach the player and the internet only through what the app gives them. Each runs on its own, so a slow or broken plugin doesn't hold up the music. One that runs for more than 5 seconds without a break is stopped until you reload it.");
H2("The examples");
TableOf(["Plugin", "What it does"], [
  ["**Hello**", "Shows what's playing in the bottom bar and counts the tracks you've started. Needs no permissions; the one to copy when writing your own."],
  ["**Sleep timer**", "`AVAOmarchyAMP plugins call sleep-timer start 30` fades the music out and stops it after 30 minutes; `status` and `cancel` too. Needs `control`."],
  ["**ListenBrainz**", "Scrobbles to ListenBrainz: \u201cplaying now\u201d when a track starts, and a listen once you've heard half of it or 4 minutes. Paste your user token (listenbrainz.org, Settings) into its settings. Needs `http`."],
  ["**Webhook**", "Posts each new track, and each stop, as JSON to an address you set: a home-automation hook, a chat bot or a page of your own. Needs `http`."],
  ["**Hello (WebAssembly)**", "Hello again, built the way cliamp\u2019s plugins are (written by hand in WebAssembly text, so you can read it). `plugins call wasm-hello count` says how many tracks it has seen."],
], [2200, 7160]);
P("ListenBrainz only counts tracks whose names say who they're by, \u201cArtist - Title\u201d, which is how most music files are named, and skips radio.");
H2("From a terminal");
Code([
  "$ AVAOmarchyAMP plugins",
  "\u25CF hello         running   Hello 1.0",
  "\u25CB sleep-timer   off       Sleep timer 1.0",
  "$ AVAOmarchyAMP plugins enable sleep-timer",
  "Turned on Sleep timer. It may control playback, the playlist and settings.",
  "$ AVAOmarchyAMP plugins call sleep-timer start 30",
  "Stopping in 30 minutes.",
]);
TableOf(["Command", "What it does"], [
  ["`plugins`, `plugins list`", "Each plugin, whether it's running, and any problem."],
  ["`plugins enable ID`, `plugins disable ID`", "Turn one on (approving it as it is) or off."],
  ["`plugins set ID KEY VALUE`", "Change a setting, such as `plugins set webhook url https://…`."],
  ["`plugins call ID COMMAND …`", "Run one of a plugin's commands and print its answer."],
  ["`plugins reload`", "Look in the folder again and restart the plugins that are on."],
  ["`plugins logs [ID]`", "The plugins' recent log, or one plugin's."],
  ["`plugins folder`", "Where the plugins folder is."],
], [3800, 5560]);
H2("Writing one");
P("A plugin is a folder named for its id (small letters, digits and dashes), holding `plugin.json` (its name, description, permissions and settings) and `main.lua`. The script registers what it handles:");
Code([
  'amp.on("track.change", function(track)',
  '  amp.message("Now playing: " .. track.name)',
  "end)",
  "",
  'amp.command("hello", function(args)',
  '  return "Hello, " .. (args[1] or "world")',
  "end)",
]);
P("The events include `track.change`, `track.scrobble`, `playback.state`, `playback.stop`, `queue.end`, `stream.title`, `player.volume` and `player.mode`. `plugins/README.md` in the source (and in each download) lists every event and every `amp` call, with the limits.");
P("A WebAssembly plugin is written with cliamp\u2019s SDK (Go or Rust) and built with its tool, following cliamp\u2019s plugin documentation; `plugins/README.md` lists which of cliamp\u2019s calls work here. Time is counted in instructions rather than seconds, about the same 5 seconds\u2019 work per event, and a plugin that crashes starts afresh at the next event (five crashes in a row stop it).");

H1("Building it yourself");
P("You need the .NET 10 SDK. From a copy of the source:");
Code([
  "dotnet build AVAOmarchyAMP.slnx",
  "dotnet test AVAOmarchyAMP.slnx",
  "dotnet run --project src/OmarchyAmp.Avalonia -- ~/Music",
]);
P("To make a single file for any system:");
Code([
  "dotnet publish src/OmarchyAmp.Avalonia -c Release -r linux-arm64 --self-contained \\",
  "  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true",
]);
P("`win-x64`, `win-arm64`, `osx-x64`, `osx-arm64`, `linux-x64` and `linux-arm64` all work, and the project's continuous integration builds each of them. Sound goes out through OpenAL Soft, which comes inside the build for every system.");
H2("This guide");
P("`docs/manual/build.sh` takes the pictures (from the app itself, through its tests), then builds this guide as a Word document and a PDF. It needs Node, ImageMagick and LibreOffice.");

H1("Questions and answers");
H3("macOS won't open AVAOmarchyAMP, or says it is damaged.");
P("macOS holds back any downloaded app that isn't signed with an Apple developer ID. After the first try, click **Open Anyway** in **System Settings › Privacy & Security**. If it says the app is damaged, it isn't: clear the download mark once with `xattr -dr com.apple.quarantine AVAOmarchyAMP.app` in Terminal, in the folder the app is in (chapter 3).");
H3("There's no sound.");
P("Check the volume slider, and the **Output** button: if it names an output, make sure that is the one you are listening to, or choose Default. If the app couldn't open a sound device it says so in the bottom bar; it still runs, but can't play.");
H3("A FLAC (or M4A, Opus…) file won't play.");
P("The app plays these by itself. If one still won't, the file may be damaged, or use a rare codec the built-in FFmpeg leaves out: installing `ffmpeg` (`winget install ffmpeg`, `brew install ffmpeg`, or your package manager) lets the app hand those over to it.");
H3("A dialog says something went wrong.");
Img("problem.png", "A search stopped by the network: the reason, what to do, and a way round it.", 3.9);
P("It gives the reason in plain words and, where there is one, what to do about it. **Details** shows the technical side, and **Copy** copies all of it, to send to whoever looks after the network. When a station search fails over SSL, **Search without SSL** turns on **No SSL** (chapter 9) and searches again.");
H3("A station won't play.");
P("Stations come and go. If it says it couldn't connect, try again later or find another with Search online.");
P("If it says the station *sent no audio* or *went quiet*, the station answered but no sound came: it may be overloaded, between programmes, or not streaming to your country. When the decoder gives up on a station, its own reason is shown in brackets, such as *Server returned 403 Forbidden* (the station turned the app away).");
H3("Why can't I seek or change the speed on the radio?");
P("A live station plays as it is sent: there is nothing ahead to skip to, and it can't be played faster than it arrives. A station's songs (chapter 9) can be sought and sped up, because they play as files.");
H3("Why doesn't Tracks › show on every station?");
P("Only cliamp's stations publish the songs they play. Radio Browser's stations and your own don't.");
H3("My server won't sign in.");
P("Check the address by opening it in a browser on the same computer: it should show the server's own sign-in page. Include the port (Navidrome's is usually 4533, Jellyfin's 8096, Plex's 32400) and `https://` if the server uses it. Jellyfin needs version 10.9 or later. For Plex, copy the token again: it changes when you sign out of Plex everywhere.");
H3("A track from my server won't play.");
P("Every format plays, as files on your computer do. If one track won't, try it again: the server may have been busy. A track the server can't send says why in the bottom bar.");
H3("The Web tab says it needs yt-dlp.");
P("Install yt-dlp (chapter 12) and search again. If it is installed but not found, make sure it is on the path; the app also looks in `~/.local/bin`, where pipx puts it.");
H3("A video won't play, or a search fails.");
P("The message comes from yt-dlp. A private, removed or age-restricted video can't be played. For anything else, update yt-dlp (`yt-dlp -U`), since the sites change.");
H3("The theme doesn't follow my desktop.");
P("Make sure the theme is **System** (the Theme button says which). On Linux outside Omarchy it reads the desktop's settings portal and then GNOME's setting; where neither says, it is dark. Choose Light or Dark yourself if yours says nothing.");
H3("A plugin says it changed, and won't start.");
P("Its files changed after you turned it on (an update, or your own edit). Look at what changed if you didn't change it yourself, then turn it on again in Plugins to approve it as it is now.");
H3("A plugin stopped, or isn't doing anything.");
P("Open Plugins and choose it: the reason is shown under its description, and errors, with the line they happened on, are in its log (also `AVAOmarchyAMP plugins logs ID`). Fix it, then press Reload.");
H3("The window is too short.");
P("Tiling desktops can make it short; it then scrolls. Make it taller, or hide the equalizer, to see more.");

H1("Licence and acknowledgements");
P("AVAOmarchyAMP is open source under the MIT licence, by Lonnie Watson.");
Bullets([
  "Inspired by cliamp, by Bjarne Øverli, and by Winamp.",
  "Built with .NET 10 and Avalonia, with CommunityToolkit.Mvvm; sound through OpenAL Soft (by Silk.NET); MP3 decoded by NLayer and Ogg Vorbis by NVorbis; other formats by FFmpeg 9.1 (LGPL), built into the app. `THIRD-PARTY-NOTICES.md` lists their licences.",
  "Radio stations from cliamp (radio.cliamp.stream) and Radio Browser (radio-browser.info). The song lists and station names in the pictures are cliamp's.",
  "Pages from the web are read by yt-dlp (github.com/yt-dlp/yt-dlp), which the app runs when it is installed. The search results in the pictures are made up.",
  "Navidrome, Jellyfin and Plex are their makers' products; the app talks to them through their published APIs (Subsonic's, Jellyfin's and Plex's). The server in the pictures is made up.",
  "Theme palettes are after Nord, Dracula, Solarized, Monokai, Gruvbox, One Dark, Tokyo Night and Catppuccin, whose authors publish them for anyone to use.",
]);
// ───────────── the title page and contents ─────────────
const cover = fs.readFileSync(path.join(images, "player.png"));
const coverW = 250, coverH = Math.round(coverW * cover.readUInt32BE(20) / cover.readUInt32BE(16));
const titlePage = [
  new Paragraph({ spacing: { before: 1200 }, children: [new TextRun({ text: "AVAOmarchyAMP", font: FONT, size: 72, bold: true, color: INK })] }),
  new Paragraph({ spacing: { after: 240 }, border: { bottom: { style: BorderStyle.SINGLE, size: 12, color: ACCENT, space: 8 } }, children: [new TextRun({ text: "User Guide", font: FONT, size: 40, color: ACCENT })] }),
  new Paragraph({ spacing: { after: 120 }, children: [new TextRun({ text: "A Winamp-style music player for Windows, macOS and Linux: your music, your music server, the web, internet radio, a visualizer, an equalizer, and themes.", size: 26, color: MUTED, italics: true })] }),
  new Paragraph({ spacing: { before: 360 }, alignment: AlignmentType.CENTER, children: [new ImageRun({ type: "png", data: cover, transformation: { width: coverW, height: coverH }, altText: { title: "AVAOmarchyAMP playing", description: "The player in Omarchy's Tokyo Night theme", name: "cover" } })] }),
  new Paragraph({ spacing: { before: 480 }, children: [new TextRun({ text: `Version ${version}`, size: 24, bold: true, color: INK })] }),
  new Paragraph({ children: [new TextRun({ text: today, size: 22, color: MUTED })] }),
  new Paragraph({ children: [new PageBreak()] }),
  new Paragraph({ heading: HeadingLevel.HEADING_1, children: [new TextRun("Contents")] }),
  ...contents.map((c) => new Paragraph({
    spacing: { after: 80 },
    children: [new InternalHyperlink({ anchor: c.id, children: [new TextRun({ text: c.text, color: INK, size: 23 })] })],
  })),
];

const doc = new Document({
  creator: "AVAOmarchyAMP",
  title: "AVAOmarchyAMP User Guide",
  description: `User guide for AVAOmarchyAMP ${version}`,
  styles: {
    default: { document: { run: { font: FONT, size: 22, color: INK } } },
    paragraphStyles: [
      { id: "Heading1", name: "Heading 1", basedOn: "Normal", next: "Normal", quickFormat: true, run: { font: FONT, size: 36, bold: true, color: ACCENT }, paragraph: { spacing: { before: 120, after: 200 }, keepNext: true, outlineLevel: 0 } },
      { id: "Heading2", name: "Heading 2", basedOn: "Normal", next: "Normal", quickFormat: true, run: { font: FONT, size: 28, bold: true, color: INK }, paragraph: { spacing: { before: 280, after: 120 }, keepNext: true, outlineLevel: 1 } },
      { id: "Heading3", name: "Heading 3", basedOn: "Normal", next: "Normal", quickFormat: true, run: { font: FONT, size: 23, bold: true, color: INK }, paragraph: { spacing: { before: 200, after: 80 }, keepNext: true, outlineLevel: 2 } },
    ],
  },
  numbering: { config: numberings },
  sections: [{
    properties: { page: { size: { width: 12240, height: 15840 }, margin: { top: 1440, right: 1440, bottom: 1440, left: 1440 } }, titlePage: true },
    headers: {
      default: new Header({ children: [new Paragraph({ alignment: AlignmentType.RIGHT, children: [new TextRun({ text: "AVAOmarchyAMP · User Guide", size: 16, color: MUTED })] })] }),
      first: new Header({ children: [new Paragraph({ children: [] })] }),
    },
    footers: {
      default: new Footer({ children: [new Paragraph({ alignment: AlignmentType.CENTER, children: [new TextRun({ children: ["Page ", PageNumber.CURRENT, " of ", PageNumber.TOTAL_PAGES], size: 16, color: MUTED })] })] }),
      first: new Footer({ children: [new Paragraph({ children: [] })] }),
    },
    children: [...titlePage, ...body],
  }],
});

Packer.toBuffer(doc).then((buf) => {
  fs.writeFileSync(out, buf);
  console.log(`Wrote ${out}: ${chapter} chapters, ${figure} figures.`);
});
