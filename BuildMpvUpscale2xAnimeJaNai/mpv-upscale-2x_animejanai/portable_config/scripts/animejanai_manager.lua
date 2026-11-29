-- Ctrl+E: launch AnimeJaNai Manager (the "animejanai-manager" script-message).
-- input.conf can't `run "~~/../AnimeJaNaiManager"` directly: mpv's run command
-- passes its arguments through as-is, without expanding ~~/, so the path only
-- resolves here. The Manager ships at the install root, one level above
-- portable_config (~~/ = config dir), with no extension on Linux.

local mp = require 'mp'

local exe_name = mp.get_property("platform") == "windows" and "AnimeJaNaiManager.exe" or "AnimeJaNaiManager"
local manager = mp.command_native({ "expand-path", "~~/../" .. exe_name })

-- With "settings" (the right-click menu's Show Config Editor, under the mpv-animejanai player)
-- the Manager opens on its Player tab, applies changes to this player live over its IPC endpoint,
-- and stays above its window (Windows). Ctrl+E and mpv.net send no argument and get the Manager
-- as before, which keeps working with Managers older than the Player tab.
local function manager_args(page)
    local args = { manager }
    if page ~= "settings" then
        return args
    end
    args[#args + 1] = "--page"
    args[#args + 1] = "player"
    local ipc = mp.get_property("input-ipc-server", "")
    if ipc ~= "" then
        args[#args + 1] = "--player-ipc"
        args[#args + 1] = ipc
    end
    local wid = mp.get_property_number("window-id")
    if wid and mp.get_property("platform") == "windows" then
        args[#args + 1] = "--owner-window"
        args[#args + 1] = tostring(wid)
    end
    return args
end

mp.register_script_message('animejanai-manager', function(page)
    mp.osd_message("Launching AnimeJaNai Manager...")
    -- Detached so closing mpv doesn't close the Manager.
    mp.command_native_async({
        name = "subprocess",
        args = manager_args(page),
        detach = true,
        playback_only = false,
    }, function() end)
end)
