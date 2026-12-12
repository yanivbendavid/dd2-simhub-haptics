-- DD2 -> SimHub bass shaker bridge (v2)
-- Hooks app.HitController damage handling and writes each hit to
-- reframework/data/dd2_simhub/hit.txt as "seq|kind|intensity".
-- kind: dealt (you / your weapon hit something) | taken (you got hit) | other
-- The SimHub plugin "DD2 Haptics" watches that file and pulses the shakers.
-- The first 40 hits are also written to dd2_simhub/debug_hits.json for tuning.

local OUT_FILE = "dd2_simhub/hit.txt"
local DEBUG_FILE = "dd2_simhub/debug_hits.json"
local CFG_FILE = "dd2_simhub/config.json"

local cfg = {
    enabled = true,
    on_dealt = true,
    on_taken = true,
    on_other = false,          -- hits between NPCs / pawns
    damage_full_scale = 400.0, -- damage mapped to 100% strength
    min_intensity = 0.45,
    cooldown_ms = 60,          -- ignore repeat events on the same target within this window
}
do
    local ok, saved = pcall(json.load_file, CFG_FILE)
    if ok and type(saved) == "table" then
        for k, v in pairs(saved) do if cfg[k] ~= nil then cfg[k] = v end end
    end
end

local seq = 0
local stats = { dealt = 0, taken = 0, other = 0, skipped = 0, last = "-" }
local hooked, hook_n = {}, 0
local seen_this_frame = {}
local last_by_target = {}
local debug_hits, debug_max = {}, 40
local dinfo_fields = {}   -- { name=, type=, is_obj=, is_num= }
local damage_field = nil
local last_match_field = "-"

local hit_td = sdk.find_type_definition("app.HitController")
local dinfo_td = sdk.find_type_definition("app.HitController.DamageInfo")

local function addr(o)
    if o == nil then return nil end
    local ok, a = pcall(function() return o:get_address() end)
    if ok then return a end
    return nil
end

local function tname(o)
    local ok, n = pcall(function() return o:get_type_definition():get_full_name() end)
    return ok and n or nil
end

local function to_gameobject(o)
    if o == nil then return nil end
    if tname(o) == "via.GameObject" then return o end
    local ok, go = pcall(function() return o:call("get_GameObject") end)
    if ok and go then return go end
    ok, go = pcall(function() return o:call("get_Owner") end)
    if ok and go and tname(go) == "via.GameObject" then return go end
    return nil
end

local function go_name(go)
    local ok, n = pcall(function() return go:call("get_Name") end)
    return ok and tostring(n) or "?"
end

-- true if go is the player or anything parented under the player (weapon, shield...)
local function belongs_to(go, player_addr)
    local cur = go
    for _ = 1, 8 do
        if cur == nil then return false end
        if addr(cur) == player_addr then return true end
        local ok, tr = pcall(function() return cur:call("get_Transform") end)
        if not ok or not tr then return false end
        local ok2, parent = pcall(function() return tr:call("get_Parent") end)
        if not ok2 or not parent then return false end
        local ok3, pgo = pcall(function() return parent:call("get_GameObject") end)
        if not ok3 then return false end
        cur = pgo
    end
    return false
end

local function player_go()
    local cm = sdk.get_managed_singleton("app.CharacterManager")
    if not cm then return nil end
    local ok, ch = pcall(function() return cm:call("get_ManualPlayer") end)
    if not ok or not ch then return nil end
    return to_gameobject(ch)
end

local NUM = { ["System.Single"]=1, ["System.Int32"]=1, ["System.Double"]=1, ["System.UInt32"]=1, ["System.Int64"]=1 }
if dinfo_td then
    for _, f in ipairs(dinfo_td:get_fields()) do
        if not f:is_static() then
            local t = f:get_type()
            local tn = t:get_full_name()
            local entry = { name = f:get_name(), type = tn, is_num = NUM[tn] ~= nil,
                            is_obj = (not t:is_value_type()) and tn ~= "System.String" }
            table.insert(dinfo_fields, entry)
            local ln = entry.name:lower()
            if not damage_field and entry.is_num and (ln:find("damage") or ln:find("dmg")) then
                damage_field = entry.name
            end
        end
    end
end

local function emit(kind, intensity)
    seq = seq + 1
    stats[kind] = stats[kind] + 1
    stats.last = string.format("%s %.2f", kind, intensity)
    fs.write(OUT_FILE, string.format("%d|%s|%.3f", seq, kind, intensity))
end

local function now_ms() return os.clock() * 1000.0 end

local function handle(method_name, victim_hc, dinfo)
    if not cfg.enabled or dinfo == nil then return end
    local a = addr(dinfo)
    if a then
        if seen_this_frame[a] then return end
        seen_this_frame[a] = true
    end

    local victim_go = victim_hc and to_gameobject(victim_hc) or nil
    local victim_addr = addr(victim_go) or 0
    local pgo = player_go()
    local pa = addr(pgo)

    local kind = "other"
    local matched = nil
    local dbg = (#debug_hits < debug_max) and { method = method_name, victim = victim_go and go_name(victim_go) or "?", fields = {} } or nil

    if pa and victim_addr == pa then
        kind = "taken"
    end

    for _, f in ipairs(dinfo_fields) do
        if f.is_obj then
            local ok, v = pcall(function() return dinfo:get_field(f.name) end)
            if ok and v and type(v) == "userdata" then
                local go = to_gameobject(v)
                if dbg then dbg.fields[f.name] = f.type .. " -> " .. (go and go_name(go) or "(no GameObject)") end
                if kind == "other" and pa and go and addr(go) ~= victim_addr and belongs_to(go, pa) then
                    kind = "dealt"; matched = f.name
                end
            end
        elseif dbg and f.is_num then
            local ok, v = pcall(function() return dinfo:get_field(f.name) end)
            if ok then dbg.fields[f.name] = tostring(v) end
        end
    end
    if matched then last_match_field = matched end

    local dmg = nil
    if damage_field then
        local ok, v = pcall(function() return dinfo:get_field(damage_field) end)
        if ok and type(v) == "number" then dmg = v end
    end

    if dbg then
        dbg.kind = kind
        table.insert(debug_hits, dbg)
        json.dump_file(DEBUG_FILE, { player = pgo and go_name(pgo) or "none", damage_field = damage_field, hits = debug_hits })
    end

    if (kind == "dealt" and not cfg.on_dealt) or (kind == "taken" and not cfg.on_taken)
       or (kind == "other" and not cfg.on_other) then
        stats.skipped = stats.skipped + 1
        return
    end

    local t = now_ms()
    local prev = last_by_target[victim_addr]
    if prev and t - prev < cfg.cooldown_ms then return end
    last_by_target[victim_addr] = t

    local intensity = 0.75
    if dmg and dmg > 0 then
        intensity = math.min(1.0, math.max(cfg.min_intensity, dmg / cfg.damage_full_scale))
    end
    emit(kind, intensity)
end

if hit_td and dinfo_td then
    for _, m in ipairs(hit_td:get_methods()) do
        local idx = nil
        for i, pt in ipairs(m:get_param_types() or {}) do
            if pt:get_full_name() == "app.HitController.DamageInfo" then idx = i break end
        end
        local name = m:get_name()
        local ln = name:lower()
        if idx and ln:find("damage") and not ln:find("^is") and not ln:find("^can")
           and not ln:find("^check") and not ln:find("^get") then
            local static = m:is_static()
            local arg_i = static and (idx + 1) or (idx + 2)
            hook_n = hook_n + 1
            local key = name .. "#" .. tostring(hook_n)
            hooked[key] = 0
            local ok, err = pcall(function()
                sdk.hook(m, function(args)
                    hooked[key] = hooked[key] + 1
                    local victim = (not static) and sdk.to_managed_object(args[2]) or nil
                    local dinfo = sdk.to_managed_object(args[arg_i])
                    local ok2, e2 = pcall(handle, name, victim, dinfo)
                    if not ok2 then log.warn("[DD2 SimHub] " .. tostring(e2)) end
                end, function(retval) return retval end)
            end)
            if not ok then hooked[key] = nil; log.warn("[DD2 SimHub] hook failed " .. name .. ": " .. tostring(err)) end
        end
    end
end

re.on_frame(function() seen_this_frame = {} end)

re.on_draw_ui(function()
    if not imgui.tree_node("DD2 SimHub Bass Shaker") then return end
    local changed, c = false, false
    c, cfg.enabled = imgui.checkbox("Enabled", cfg.enabled); changed = changed or c
    c, cfg.on_dealt = imgui.checkbox("Pulse when I hit something", cfg.on_dealt); changed = changed or c
    c, cfg.on_taken = imgui.checkbox("Pulse when I get hit", cfg.on_taken); changed = changed or c
    c, cfg.on_other = imgui.checkbox("Pulse on all other hits (NPCs/pawns)", cfg.on_other); changed = changed or c
    c, cfg.damage_full_scale = imgui.drag_float("Damage for 100% strength", cfg.damage_full_scale, 5, 10, 5000); changed = changed or c
    c, cfg.min_intensity = imgui.drag_float("Minimum strength", cfg.min_intensity, 0.01, 0, 1); changed = changed or c
    c, cfg.cooldown_ms = imgui.drag_float("Same-target cooldown (ms)", cfg.cooldown_ms, 1, 0, 500); changed = changed or c
    if changed then json.dump_file(CFG_FILE, cfg) end
    if imgui.button("Send test pulse") then emit("dealt", 1.0) end
    imgui.same_line()
    if imgui.button("Reset debug log") then debug_hits = {} end

    imgui.text(string.format("Sent  dealt:%d  taken:%d  other:%d   filtered:%d   last:%s",
        stats.dealt, stats.taken, stats.other, stats.skipped, stats.last))
    imgui.text("Attacker matched via field: " .. last_match_field)
    imgui.text("Damage field: " .. tostring(damage_field) .. "    debug hits logged: " .. #debug_hits .. "/" .. debug_max)
    if imgui.tree_node("Hooked methods (fire counts)") then
        for k, v in pairs(hooked) do imgui.text(k .. "  " .. v) end
        imgui.tree_pop()
    end
    imgui.tree_pop()
end)

log.info("[DD2 SimHub] v2 loaded; hooks=" .. hook_n .. " damage=" .. tostring(damage_field))
