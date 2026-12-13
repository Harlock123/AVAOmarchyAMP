-- Hello: the example to start from. It needs no permissions.
-- Try:  AVAOmarchyAMP plugins enable hello
--       AVAOmarchyAMP plugins call hello count

local prefix = amp.config.prefix ~= "" and amp.config.prefix or "Now playing"

amp.on("track.change", function(track)
  amp.message(prefix .. ": " .. track.name, 5)

  -- The store keeps values between runs (as JSON, in plugin-data/hello.json).
  local heard = (amp.store.get("heard") or 0) + 1
  amp.store.set("heard", heard)
  amp.log("track", heard, track.name)
end)

amp.command("count", function()
  local heard = amp.store.get("heard") or 0
  return ("You've started %d %s with Hello on."):format(heard, heard == 1 and "track" or "tracks")
end)

amp.command("reset", function()
  amp.store.delete("heard")
  return "Count reset."
end)
