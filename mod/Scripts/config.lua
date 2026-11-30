-- CustomBGM 配置与工具模块（v0.1）
local M = {}

-- 简易 INI 解析：支持 [section]、key = value、# ; 注释、值引号剥离
function M.loadIni(path)
    local t = {}
    local f = io.open(path, 'r')
    if not f then return t end
    local section = t
    for line in f:lines() do
        local s = line:gsub('%s+$', ''):gsub('^%s+', '')
        if s:sub(1, 1) == '[' and s:sub(-1) == ']' then
            local nm = s:sub(2, -2):lower()
            t[nm] = t[nm] or {}
            section = t[nm]
        else
            local k, v = s:match('^([^=#;][^=]-)%s*=%s*(.*)$')
            if k and v then
                k = k:gsub('^%s+', ''):gsub('%s+$', ''):lower()
                v = v:gsub('^%s+', ''):gsub('%s+$', ''):gsub('^"(.*)"$', '%1')
                section[k] = v
            end
        end
    end
    f:close()
    return t
end

-- 上溯 n 层目录（dir 以分隔符结尾）
function M.parent(dir, n)
    local d = dir
    for _ = 1, n do
        d = d:gsub('[/\\][^/\\]+[/\\]$', '/')
    end
    return d
end

function M.fileExists(p)
    if not p then return false end
    local f = io.open(p, 'rb')
    if f then f:close() return true end
    return false
end

-- 路径是否存在：文件【或文件夹】都算（v0.6.8，响应 Nexus "better playlist detection"）
-- 为什么不能只用 io.open 判存在：Windows 下 fopen 打不开文件夹（errno=13 Permission denied），
-- 而歌单池配置项（player.ini [files] 某键填文件夹路径）填的正是文件夹 →
-- 旧版把"池子存在"误判成"音乐文件缺失"：F7 面板该行显示 ×，试播直接闪"找不到"，但实际能播。
-- 按 errno 区分（Lua 5.4 的 io.open 会返回 errno）：
--   打开成功            → 是文件
--   errno == 13 EACCES  → 是文件夹（Windows 不允许 fopen 目录）
--   errno == 2  ENOENT  → 真的不存在
-- 坑：路径尾部带分隔符时 Windows 反而返回 ENOENT（实测），所以先剥掉尾部斜杠再判断。
function M.pathExists(p)
    if not p or p == '' then return false end
    local probe = p:gsub('[/\\]+$', '')
    if probe == '' then return false end
    local f, msg, code = io.open(probe, 'rb')
    if f then f:close() return true end
    if code == 13 then return true end
    -- 兜底：errno 拿不到时按错误文案判断（不同 CRT 行为可能略有差异）
    if type(msg) == 'string' and msg:find('ermission') then return true end
    return false
end

-- 字符串->布尔（'1'/'true'/'on' 视为开）
function M.bool(v, default)
    if type(v) == 'string' then
        v = v:lower()
        if v == '1' or v == 'true' or v == 'on' or v == 'yes' then return true end
        if v == '0' or v == 'false' or v == 'off' or v == 'no' then return false end
    end
    return default
end

function M.num(v, default, lo, hi)
    local n = tonumber(v)
    if not n then return default end
    if lo and n < lo then n = lo end
    if hi and n > hi then n = hi end
    return n
end

return M
