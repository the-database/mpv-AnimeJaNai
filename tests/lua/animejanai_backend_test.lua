-- Checks portable_config/scripts/animejanai_backend.lua against made-up PCs: the CUDA backend's
-- names, which GPUs it runs on with and without TensorRT, the DirectML switch (and what it writes
-- into animejanai.conf), and the GPU pick. The script runs as mpv runs it, against a stand-in for
-- mpv's Lua API and an in-memory file system; ANIMEJANAI_NVIDIA_GPUS stands in for nvidia-smi.
--
--   luajit tests/lua/animejanai_backend_test.lua      (mpv's Lua is 5.1 / LuaJIT)
--
-- Exits nonzero on a failure.

local here = (arg and arg[0] or ''):match('^(.*)[/\\]') or '.'
local script = here .. '/../../BuildMpvUpscale2xAnimeJaNai/mpv-upscale-2x_animejanai/portable_config/scripts/animejanai_backend.lua'

-- A small JSON reader (objects, arrays, strings, numbers, true/false/null): mp.utils.parse_json.
local function parse_json(text)
    local pos = 1
    local function ws() pos = text:find('[^%s]', pos) or #text + 1 end
    local value
    local function str()
        local out = {}
        pos = pos + 1
        while true do
            local c = text:sub(pos, pos)
            if c == '' then error('unterminated string') end
            if c == '"' then pos = pos + 1; break end
            if c == '\\' then
                local e = text:sub(pos + 1, pos + 1)
                out[#out + 1] = ({ n = '\n', t = '\t', r = '\r', b = '\b', f = '\f' })[e] or e
                pos = pos + 2
            else
                out[#out + 1] = c
                pos = pos + 1
            end
        end
        return table.concat(out)
    end
    value = function()
        ws()
        local c = text:sub(pos, pos)
        if c == '{' then
            local t = {}
            pos = pos + 1; ws()
            if text:sub(pos, pos) == '}' then pos = pos + 1; return t end
            while true do
                ws(); local k = str(); ws(); pos = pos + 1 -- ':'
                t[k] = value(); ws()
                local d = text:sub(pos, pos); pos = pos + 1
                if d == '}' then return t end
            end
        elseif c == '[' then
            local t = {}
            pos = pos + 1; ws()
            if text:sub(pos, pos) == ']' then pos = pos + 1; return t end
            while true do
                t[#t + 1] = value(); ws()
                local d = text:sub(pos, pos); pos = pos + 1
                if d == ']' then return t end
            end
        elseif c == '"' then
            return str()
        elseif text:sub(pos, pos + 3) == 'true' then pos = pos + 4; return true
        elseif text:sub(pos, pos + 4) == 'false' then pos = pos + 5; return false
        elseif text:sub(pos, pos + 3) == 'null' then pos = pos + 4; return nil
        else
            local n = text:match('^-?[%d%.eE+-]+', pos)
            if not n then error('bad json at ' .. pos) end
            pos = pos + #n
            return tonumber(n)
        end
    end
    local ok, v = pcall(value)
    return ok and v or nil
end

local ROOT = '/ajn'
local CONF = ROOT .. '/animejanai/animejanai.conf'
local INF = ROOT .. '/animejanai/inference'
local SYSROOT = 'C:\\Windows'
local NVCUDA = SYSROOT .. '\\System32\\nvcuda.dll'

-- Runs the script once on a made-up PC:
--   platform  'windows' (default) or 'linux'
--   conf      animejanai.conf's text
--   files     more files (path -> content); the Windows ones get nvcuda.dll unless nvcuda == false
--   gpus      ANIMEJANAI_NVIDIA_GPUS ("uuid, 8.6, name;..."), nil for none
--   trt       the TensorRT runtime in the inference folder; native: aji_cuda there
--   props     mpv properties already set (e.g. vulkan-device)
--   subprocess(args) -> result table, for aji-runtime location --json
-- Returns what the script did: conf (its text afterwards), props, info/warn/error lines,
-- commands, and osd (the hints check_components queues for the OSD).
local function run(pc)
    local windows = (pc.platform or 'windows') == 'windows'
    local files = {}
    for k, v in pairs(pc.files or {}) do files[k] = v end
    files[CONF] = pc.conf or '[global]\nbackend=CUDA\n'
    if windows and pc.nvcuda ~= false then files[NVCUDA] = '' end
    if pc.trt then
        files[INF .. '/' .. (windows and 'nvinfer_11.dll' or 'libnvinfer.so.11')] = ''
        files[INF .. '/' .. (windows and 'nvinfer_builder_resource_sm86.dll' or 'libnvinfer_builder_resource_sm86.so')] = ''
    end
    if pc.native ~= false then
        files[INF .. '/' .. (windows and 'aji_cuda.dll' or 'libaji_cuda.so')] = ''
    end
    local env = { SystemRoot = SYSROOT, ANIMEJANAI_NVIDIA_GPUS = pc.gpus }
    for k, v in pairs(pc.env or {}) do env[k] = v end

    local props = { platform = windows and 'windows' or 'linux', ['vulkan-device'] = '',
                    ['d3d11-adapter'] = '', ['d3d11-adapter-preference'] = 'default' }
    for k, v in pairs(pc.props or {}) do props[k] = v end
    local out = { info = {}, warn = {}, error = {}, commands = {}, osd = {}, props = props }

    local fake_io = {
        open = function(path, mode)
            mode = mode or 'r'
            if mode:find('w') then
                local buf = {}
                return {
                    write = function(_, s) buf[#buf + 1] = s end,
                    close = function() files[path] = table.concat(buf) end,
                }
            end
            local content = files[path]
            if not content then return nil end
            -- text mode on Windows: CRLF reads as LF
            local text = (mode:find('b') or not windows) and content or content:gsub('\r\n', '\n')
            return {
                read = function() return text end,
                lines = function() return text:gmatch('([^\n]*)\n?') end,
                close = function() end,
            }
        end,
    }
    local function is_dir(path)
        local prefix = path:gsub('[/\\]$', '') .. '/'
        for k in pairs(files) do
            if k:sub(1, #prefix) == prefix then return true end
        end
        return false
    end
    local utils = {
        file_info = function(path)
            if files[path] then return { is_file = true } end
            if is_dir(path) then return { is_dir = true } end
            return nil
        end,
        join_path = function(a, b) return (b:match('^%a:') or b:match('^/')) and b or a .. '/' .. b end,
        readdir = function(dir, what)
            local list, prefix = {}, dir .. '/'
            for k in pairs(files) do
                local rest = k:sub(1, #prefix) == prefix and k:sub(#prefix + 1)
                if rest and not rest:find('/') then list[#list + 1] = rest end
            end
            return list
        end,
        parse_json = parse_json,
    }
    local mp = {
        get_property = function(name) return props[name] end,
        get_property_number = function(name, default) return tonumber(props[name]) or default end,
        get_property_native = function(name) return props[name] end,
        set_property = function(name, value) props[name] = value; return true end,
        set_property_native = function(name, value) props[name] = value; return true end,
        command_native = function(cmd)
            if cmd[1] == 'expand-path' then
                return (cmd[2]:gsub('^~~/%.%./', ROOT .. '/'))
            end
            if cmd.name == 'subprocess' then
                return pc.subprocess and pc.subprocess(cmd.args) or { status = 1, stdout = '' }
            end
        end,
        commandv = function(...) out.commands[#out.commands + 1] = table.concat({ ... }, ' ') end,
        register_event = function(name, fn)
            if name == 'file-loaded' then out.file_loaded = out.file_loaded or {}; table.insert(out.file_loaded, fn) end
        end,
        register_script_message = function() end,
        add_timeout = function(_, fn) fn() end,
        osd_message = function(text) out.osd[#out.osd + 1] = text end,
    }
    local msg = {
        info = function(s) out.info[#out.info + 1] = s end,
        warn = function(s) out.warn[#out.warn + 1] = s end,
        error = function(s) out.error[#out.error + 1] = s end,
    }
    local modules = { mp = mp, ['mp.msg'] = msg, ['mp.utils'] = utils }
    local sandbox = setmetatable({
        require = function(name) return modules[name] or require(name) end,
        io = fake_io,
        os = { getenv = function(k) return env[k] end },
    }, { __index = _G })
    local chunk = assert(loadfile(script))
    setfenv(chunk, sandbox)
    chunk()
    for _, fn in ipairs(out.file_loaded or {}) do fn() end
    out.conf = files[CONF]
    out.all = table.concat(out.info, '\n') .. '\n' .. table.concat(out.warn, '\n') .. '\n' ..
        table.concat(out.error, '\n') .. '\n' .. table.concat(out.osd, '\n')
    return out
end

local failures, count = 0, 0
local function check(ok, what, detail)
    count = count + 1
    if ok then
        print('ok   ' .. what)
    else
        failures = failures + 1
        print('FAIL ' .. what .. (detail and ('\n     ' .. tostring(detail):gsub('\n', '\n     ')) or ''))
    end
end
local function has(list, pattern)
    for _, s in ipairs(list) do
        if s:find(pattern, 1, true) then return true end
    end
    return false
end
local function conf_value(conf, key)
    return conf:match('\n' .. key:gsub('%-', '%%-') .. '=([^\r\n]*)') or conf:match('^' .. key .. '=([^\r\n]*)')
end

local RTX3080 = 'GPU-AAA, 8.6, NVIDIA GeForce RTX 3080'
local RTX2080 = 'GPU-BBB, 7.5, NVIDIA GeForce RTX 2080'
local GTX1080 = 'GPU-CCC, 6.1, NVIDIA GeForce GTX 1080'
local NATIVE_NOTICE = 'CUDA runs on its built-in kernels. TensorRT is optional, only needed for custom models they can\'t run'

-- every CUDA spelling is one backend (CUDA frames, no switch) with TensorRT installed
for _, name in ipairs({ 'CUDA', 'cuda', 'CUDA-Native', 'TensorRT', 'tensorrt', 'TensorRT-RTX', 'trt-rtx' }) do
    local r = run({ conf = '[global]\nbackend=' .. name .. '\n', gpus = RTX3080, trt = true })
    check(r.props.hwdec == 'nvdec' and conf_value(r.conf, 'backend') == name and #r.osd == 0 and
          has(r.info, 'backend cuda -> hwdec=nvdec'),
          'backend=' .. name .. ' is CUDA (nvdec, conf unchanged)', r.all)
end
do
    local r = run({ conf = '[global]\nlogging=yes\n', gpus = RTX3080, trt = true })
    check(r.props.hwdec == 'nvdec' and has(r.info, 'backend cuda'), 'no backend= is CUDA, as libaji reads it', r.all)
end

-- Full: TensorRT installed
do
    local r = run({ gpus = RTX2080, trt = true })
    check(r.props.hwdec == 'nvdec' and #r.osd == 0 and not has(r.info, NATIVE_NOTICE),
          'RTX 2080 with TensorRT: CUDA, no hint', r.all)
end

-- NativeOnly: no TensorRT, aji_cuda, RTX 30+: CUDA runs, an info line, no OSD hint, no switch
for _, platform in ipairs({ 'windows', 'linux' }) do
    local r = run({ platform = platform, gpus = RTX3080 })
    check(r.props.hwdec == 'nvdec' and conf_value(r.conf, 'backend') == 'CUDA' and #r.osd == 0 and
          has(r.info, NATIVE_NOTICE) and #r.commands == 0,
          platform .. ': RTX 3080 without TensorRT runs the built-in kernels (NativeOnly)', r.all)
end

-- NeedsTensorRT on Windows: the DirectML switch, with a hint that names the GPU
do
    local r = run({ gpus = RTX2080 })
    check(conf_value(r.conf, 'backend') == 'DirectML' and conf_value(r.conf, 'backend_auto_fallback') == 'yes' and
          r.props.hwdec == 'd3d11va' and r.props['gpu-api'] == 'd3d11',
          'RTX 2080 without TensorRT: switched to DirectML', r.conf)
    check(has(r.osd, 'NVIDIA GeForce RTX 2080 (compute 7.5) needs the TensorRT component') and
          has(r.osd, 'Ctrl+E') and not has(r.info, NATIVE_NOTICE),
          'RTX 2080 without TensorRT: the hint says it needs the TensorRT component', r.all)
    check(not conf_value(r.conf, 'backend_auto_fallback_from'), 'a CUDA switch writes no backend_auto_fallback_from', r.conf)
end
do
    local r = run({ gpus = RTX3080, native = false })
    check(conf_value(r.conf, 'backend') == 'DirectML', 'RTX 3080 without TensorRT or aji_cuda: DirectML', r.all)
end
-- compute unknown (nvidia-smi output it can't read, or no nvidia-smi) and no TensorRT: nothing is
-- decided in the script (the Manager reads the GPUs through NVML and switches if it must; switching
-- here too would flap): CUDA stays, with a hint, and libaji says if the GPU can't run the kernels
for _, case in ipairs({ { 'not, a gpu line', 'unreadable output' }, { nil, 'no nvidia-smi' } }) do
    for _, platform in ipairs({ 'windows', 'linux' }) do
        local r = run({ platform = platform, gpus = case[1] })
        check(conf_value(r.conf, 'backend') == 'CUDA' and r.props.hwdec == 'nvdec' and #r.commands == 0 and
              has(r.osd, 'GeForce RTX 20 / GTX 16 series GPUs need it') and not has(r.info, NATIVE_NOTICE),
              platform .. ', ' .. case[2] .. ', no TensorRT: CUDA stays, with a hint', r.all)
    end
end
do
    -- without the built-in kernels CUDA can't run on any GPU: that is known without the GPUs
    local r = run({ gpus = nil, native = false })
    check(conf_value(r.conf, 'backend') == 'DirectML' and has(r.osd, 'the TensorRT runtime is not installed'),
          'no nvidia-smi, no TensorRT and no aji_cuda: DirectML', r.all)
end
do
    local r = run({ gpus = RTX3080, trt = true, nvcuda = false })
    check(conf_value(r.conf, 'backend') == 'DirectML' and has(r.warn, 'no NVIDIA GPU driver'),
          'no NVIDIA driver: DirectML', r.all)
end
do
    local r = run({ gpus = RTX3080, conf = '[global]\nbackend=DirectML\n' })
    check(conf_value(r.conf, 'backend') == 'DirectML' and r.props.hwdec == 'd3d11va' and #r.osd == 0,
          'backend=DirectML stays', r.all)
end

-- TooOld
do
    local r = run({ gpus = GTX1080, trt = true })
    check(conf_value(r.conf, 'backend') == 'DirectML' and has(r.osd, 'Using DirectML: CUDA upscaling needs') and
          has(r.osd, 'GTX 1080 is compute 6.1'), 'GTX 1080: DirectML, says it is too old', r.all)
    r = run({ platform = 'linux', gpus = GTX1080, trt = true })
    check(has(r.commands, 'vf remove @aji') and has(r.osd, 'Upscaling is off: CUDA upscaling needs'),
          'Linux GTX 1080: the filter is taken out', r.all)
end

-- TensorRT-RTX: the switch records it, and a stale record goes
do
    local r = run({ gpus = RTX2080, conf = '[global]\r\nbackend=TensorRT-RTX\r\nlogging=yes\r\n[slot_1]\r\nprofile_name=A\r\n' })
    check(conf_value(r.conf, 'backend') == 'DirectML' and conf_value(r.conf, 'backend_auto_fallback') == 'yes' and
          conf_value(r.conf, 'backend_auto_fallback_from') == 'TensorRT-RTX',
          'TensorRT-RTX switched to DirectML writes backend_auto_fallback_from=TensorRT-RTX', r.conf)
    check(not r.conf:gsub('\r\n', ''):find('\n') and r.conf:find('backend_auto_fallback_from=TensorRT%-RTX\r\n%[slot_1%]'),
          'the switch keeps CRLF and writes the keys inside [global]', r.conf)
    r = run({ gpus = RTX2080, conf = '[global]\nbackend=trtrtx\nbackend_auto_fallback=no\nbackend_auto_fallback_from=TensorRT-RTX\n' })
    local _, n = r.conf:gsub('backend_auto_fallback_from', '')
    check(n == 1 and conf_value(r.conf, 'backend_auto_fallback') == 'yes', 'an existing key is rewritten, not duplicated', r.conf)
    r = run({ gpus = RTX2080, conf = '[global]\nbackend=CUDA\nbackend_auto_fallback_from=TensorRT-RTX\n' })
    check(conf_value(r.conf, 'backend') == 'DirectML' and not r.conf:find('backend_auto_fallback_from'),
          'a CUDA switch drops a stale backend_auto_fallback_from', r.conf)
end

-- The GPU pick: next to a GPU CUDA can't use, it runs on one it can
do
    local r = run({ gpus = RTX2080 .. ';' .. RTX3080, conf = '[global]\nbackend=CUDA\ngpu_tensorrt=bbb\n' })
    check(r.props['vulkan-device'] == 'aaa' and has(r.osd, 'RTX 2080 (compute 7.5) needs the TensorRT component') and
          has(r.osd, 'upscaling on NVIDIA GeForce RTX 3080 instead') and conf_value(r.conf, 'backend') == 'CUDA',
          'RTX 2080 chosen, no TensorRT: upscales on the RTX 3080', r.all)
    r = run({ gpus = RTX2080 .. ';' .. RTX3080, trt = true, conf = '[global]\nbackend=CUDA\ngpu_tensorrt=bbb\n' })
    check(r.props['vulkan-device'] == 'bbb' and #r.osd == 0, 'RTX 2080 chosen, TensorRT installed: the RTX 2080', r.all)
    r = run({ gpus = GTX1080 .. ';' .. RTX2080, trt = true })
    check(r.props['vulkan-device'] == 'bbb', 'GTX 1080 + RTX 2080 on Auto: the RTX 2080', r.all)
    r = run({ gpus = RTX3080 .. ';' .. RTX2080, trt = true })
    check(r.props['vulkan-device'] == '', 'two usable GPUs on Auto: mpv\'s pick', r.all)
    r = run({ gpus = RTX2080 .. ';' .. RTX3080, props = { ['vulkan-device'] = 'mine' } })
    check(r.props['vulkan-device'] == 'mine', 'a vulkan-device set in mpv.conf wins', r.all)
end

-- TensorRT's store folder on a drive that isn't connected: no switch, the store hint
do
    local r = run({
        gpus = RTX2080,
        files = {
            [INF .. '/aji-runtime.json'] = '{"trt": "E:/aji/packs/trt-runtime/11.4", "trt_builder": []}',
            [ROOT .. '/aji-runtime.exe'] = '',
        },
        subprocess = function(args)
            if args[2] == 'location' then
                return { status = 0, stdout = '{"available": false, "moved": false, "root": "E:/aji", "target": null}' }
            end
        end,
    })
    check(conf_value(r.conf, 'backend') == 'CUDA' and has(r.osd, 'E:/aji isn\'t available') and
          not has(r.info, NATIVE_NOTICE), 'TensorRT on a missing drive: kept CUDA, says to reconnect it', r.all)
end
-- the store's TensorRT pack present: installed
do
    local r = run({
        gpus = RTX2080,
        files = {
            [INF .. '/aji-runtime.json'] = '{"trt": "../../store/trt", "trt_builder": ["../../store/sm75"]}',
            [INF .. '/../../store/trt/nvinfer_11.dll'] = '',
            [INF .. '/../../store/sm75/x.dll'] = '',
        },
    })
    check(conf_value(r.conf, 'backend') == 'CUDA' and #r.osd == 0, 'TensorRT from the store counts as installed', r.all)
end

print(string.format('%d checks, %s', count, failures == 0 and 'all passed' or failures .. ' failed'))
os.exit(failures == 0 and 0 or 1)
