-- Sleep timer: stop playing after N minutes, fading out over the last few seconds.
local fade_setting = tonumber(amp.config.fade) or 30
local fade = fade_setting
local ends, timer, ticker, volume = nil, nil, nil, nil

local function clear()
  if timer then amp.cancel(timer) end
  if ticker then amp.cancel(ticker) end
  timer, ticker, ends = nil, nil, nil
end

local function restore()
  if volume then amp.volume(volume) end
  volume = nil
end

local function finish()
  clear()
  amp.stop()
  restore()
  amp.message("Sleep timer: good night", 8)
end

local function start_fade()
  volume = amp.player().volume
  local steps, step = math.max(1, math.floor(fade)), 0
  ticker = amp.every(1, function()
    step = step + 1
    amp.volume(math.floor(volume * (1 - step / steps)))
    if step >= steps then finish() end
  end)
end

amp.command("start", function(args)
  local minutes = tonumber(args[1] or "30")
  if not minutes or minutes <= 0 then error("start takes minutes, such as 30") end
  clear()
  restore()
  local seconds = minutes * 60
  fade = math.min(fade_setting, seconds) -- a short timer fades over all of it
  ends = amp.time() + seconds * 1000
  if seconds > fade then timer = amp.after(seconds - fade, start_fade) else start_fade() end
  amp.message(("Sleep timer: stopping in %g min"):format(minutes), 5)
  return ("Stopping in %g minutes."):format(minutes)
end)

amp.command("status", function()
  if not ends then return "No sleep timer." end
  local left = math.max(0, (ends - amp.time()) / 1000)
  return ("Stopping in %d:%02d."):format(math.floor(left / 60), math.floor(left % 60))
end)

amp.command("cancel", function()
  local was = ends ~= nil
  clear()
  restore()
  return was and "Sleep timer cancelled." or "No sleep timer."
end)

-- Pressing Stop yourself ends the timer too.
amp.on("playback.stop", function()
  if ends and not ticker then clear() end
end)
