-- ListenBrainz scrobbler: https://listenbrainz.readthedocs.io/en/latest/users/api/core.html
local token = amp.config.token
local server = amp.config.url ~= "" and amp.config.url or "https://api.listenbrainz.org"
local started = {}

local function metadata(track)
  local info = { media_player = "AVAOmarchyAMP", submission_client = "AVAOmarchyAMP listenbrainz plugin", submission_client_version = amp.version }
  if track.duration then info.duration_ms = math.floor(track.duration * 1000) end
  return { artist_name = track.artist, track_name = track.title, additional_info = info }
end

local function submit(kind, listen)
  local answer = amp.http.post(server .. "/1/submit-listens", { listen_type = kind, payload = { listen } },
    { Authorization = "Token " .. token })
  if answer.status ~= 200 then
    amp.warn(kind, "failed:", answer.status, answer.body)
  end
  return answer.status == 200
end

-- Only tracks that say who they're by ("Artist - Title"), and not live radio.
local function usable(track)
  return token ~= "" and track and track.artist and not track.live
end

if token == "" then
  amp.message("ListenBrainz: add your user token in Plugins to start scrobbling", 8)
end

amp.on("track.change", function(track)
  if not usable(track) then return end
  started[track.name] = math.floor(amp.time() / 1000)
  submit("playing_now", { track_metadata = metadata(track) })
end)

amp.on("track.scrobble", function(track)
  if not usable(track) then return end
  local at = started[track.name] or math.floor(amp.time() / 1000 - track.played_secs)
  if submit("single", { listened_at = at, track_metadata = metadata(track) }) then
    amp.log("scrobbled", track.name)
  end
end)
