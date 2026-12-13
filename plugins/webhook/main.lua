-- Webhook: POST {"event": "track.change", "track": {...}} to the address in its settings.
local url = amp.config.url

local function post(event, data)
  if url == "" then return end
  local ok, answer = pcall(amp.http.post, url, { event = event, track = data, player = "AVAOmarchyAMP" })
  if not ok then
    amp.warn(answer)
  elseif answer.status >= 300 then
    amp.warn(url, "answered", answer.status)
  end
end

amp.on("track.change", function(track) post("track.change", track) end)
amp.on("playback.stop", function() post("playback.stop", nil) end)
