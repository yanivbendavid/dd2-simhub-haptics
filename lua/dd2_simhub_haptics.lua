-- DD2 -> SimHub bass shaker bridge (v3)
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
    on_other = false,             -- hits between NPCs / pawns
    monster_fallback = true,      -- if the attacker can't be found, hits on monsters (ch2...) count as yours
    damage_full_scale = 400.0,    -- damage mapped to 100% strength
    min_intensity = 0.45,
    cooldown_ms = 60,             -- ignore repeat events on the same target within this window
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
local last_how = "-"

local hit_td = sdk.find_type_definition("app.HitController")
local dinfo_td = sdk.find_type_definition("app.HitController.DamageInfo")

local ATTACKER_TYPES = { ["via.GameObject"] = true, ["app.HitController"] = true, ["app.Character"] = true }
local NUM = { ["System.Single"]=1, ["System.Int32"]=1, ["System.Double"]=1, ["System.UInt32"]=1, ["System.Int64"]=1 }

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
    if go == nil then return "?" end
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

-- ---------- discover where DamageInfo may keep the attacker (incl. parent classes) ----------
local obj_fields, num_fields, attacker_getters = {}, {}, {}
local damage_field = nil
do
    local td = dinfo_td
    while td do
        local tn = td:get_full_name()
        if tn == "System.Object" or tn == "System.ValueType" then break end
        for _, f in ipairs(td:get_fields()) do
            if not f:is_static() then
                local ft = f:get_type()
                local ftn = ft:get_full_name()
                if NUM[ftn] then
                    table.insert(num_fields, f:get_name())
                    local ln = f:get_name():lower()
                    if not damage_field and ln == "damage" then damage_field = f:get_name() end
                elseif not ft:is_value_type() and ftn ~= "System.String" then
                    table.insert(obj_fields, f:get_name())
                end
            end
        end
        for _, m in ipairs(td:get_methods()) do
            local n = m:get_name()
            if not m:is_static() and m:get_num_params() == 0 and n:find("^get_") then
                local rt = m:get_return_type()
                local rtn = rt and rt:get_full_name() or ""
                local ln = n:lower()
                if ATTACKER_TYPES[rtn] or ((ln:find("attack") or ln:find("owner") or ln:find("source"))
                   and rt and not rt:is_value_type() and rtn ~= "System.String") then
                    table.insert(attacker_getters, n)
                end
            end
        end
        td = td:get_parent_type()
    end
end

local function emit(kind, intensity)
    seq = seq + 1
    stats[kind] = stats[kind] + 1
    stats.last = string.format("%s %.2f", kind, intensity)
    fs.write(OUT_FILE, string.format("%d|%s|%.3f", seq, kind, intensity))
end

local function now_ms() return os.clock() * 1000.0 end

-- Collect candidate attacker objects: DamageInfo fields/getters + other hooked-method args
local function attacker_candidates(dinfo, extra_args, dbg)
    local list = {}
    local function add(label, v)
        if v ~= nil and type(v) == "userdata" then
            local go = to_gameobject(v)
            if dbg then dbg.candidates[label] = (tname(v) or "?") .. " -> " .. (go and go_name(go) or "(no GameObject)") end
            if go then table.insert(list, { label = label, go = go }) end
        end
    end
    for _, n in ipairs(obj_fields) do
        local ok, v = pcall(function() return dinfo:get_field(n) end)
        if ok then add("field:" .. n, v) end
    end
    for _, n in ipairs(attacker_getters) do
        local ok, v = pcall(function() return dinfo:call(n) end)
        if ok then add("call:" .. n, v) end
    end
    for label, v in pairs(extra_args) do add(label, v) end
    return list
end

local function handle(method_name, victim_hc, dinfo, extra_args)
    if not cfg.enabled or dinfo == nil then return end
    local a = addr(dinfo)
    if a then
        if seen_this_frame[a] then return end
        seen_this_frame[a] = true
    end

    local victim_go = victim_hc and to_gameobject(victim_hc) or nil
    local victim_addr = addr(victim_go) or 0
    local victim_name = go_name(victim_go)
    local pgo = player_go()
    local pa = addr(pgo)

    local dbg = (#debug_hits < debug_max) and { method = method_name, victim = victim_name, candidates = {}, numbers = {} } or nil

    local kind, how = "other", nil
    local any_candidate = false
    if pa and victim_addr == pa then
        kind, how = "taken", "victim is player"
    else
        for _, c in ipairs(attacker_candidates(dinfo, extra_args, dbg)) do
            if addr(c.go) ~= victim_addr then
                any_candidate = true
                if pa and belongs_to(c.go, pa) then kind, how = "dealt", c.label break end
            end
        end
        if kind == "other" and not any_candidate and cfg.monster_fallback and victim_name:find("^ch2") then
            kind, how = "dealt", "fallback: hit on monster"
        end
    end
    if how then last_how = how end

    if dbg then
        for _, n in ipairs(num_fields) do
            local ok, v = pcall(function() return dinfo:get_field(n) end)
            if ok and v ~= 0 and v ~= 1 then dbg.numbers[n] = v end
        end
        dbg.kind = kind
        dbg.how = how
        table.insert(debug_hits, dbg)
        json.dump_file(DEBUG_FILE, { version = 3, player = go_name(pgo), damage_field = damage_field,
            attacker_getters = attacker_getters, obj_fields = obj_fields, hits = debug_hits })
    end

    if (kind == "dealt" and not cfg.on_dealt) or (kind == "taken" and not cfg.on_taken)
       or (kind == "other" and not cfg.on_other) then
        stats.skipped = stats.skipped + 1
        return nil
    end

    local t = now_ms()
    local prev = last_by_target[victim_addr]
    if prev and t - prev < cfg.cooldown_ms then return nil end
    last_by_target[victim_addr] = t
    return kind
end

local function intensity_for(dinfo)
    local dmg = nil
    if damage_field and dinfo then
        local ok, v = pcall(function() return dinfo:get_field(damage_field) end)
        if ok and type(v) == "number" then dmg = v end
    end
    if dmg and dmg > 0 then
        return math.min(1.0, math.max(cfg.min_intensity, dmg / cfg.damage_full_scale))
    end
    return 0.75
end

-- ---------- hooks ----------
if hit_td and dinfo_td then
    for _, m in ipairs(hit_td:get_methods()) do
        local ptypes = m:get_param_types() or {}
        local idx = nil
        for i, pt in ipairs(ptypes) do
            if pt:get_full_name() == "app.HitController.DamageInfo" then idx = i break end
        end
        local name = m:get_name()
        local ln = name:lower()
        if idx and ln:find("damage") and not ln:find("^is") and not ln:find("^can")
           and not ln:find("^check") and not ln:find("^get") then
            local static = m:is_static()
            local base = static and 1 or 2
            -- other args that could be the attacker
            local extra_idx = {}
            for i, pt in ipairs(ptypes) do
                if i ~= idx and ATTACKER_TYPES[pt:get_full_name()] then extra_idx[i] = pt:get_full_name() end
            end
            hook_n = hook_n + 1
            local key = name .. "#" .. tostring(hook_n)
            hooked[key] = 0
            local pending = {}
            local ok, err = pcall(function()
                sdk.hook(m, function(args)
                    hooked[key] = hooked[key] + 1
                    local victim = (not static) and sdk.to_managed_object(args[2]) or nil
                    local dinfo = sdk.to_managed_object(args[base + idx])
                    local extra = {}
                    for i, tn in pairs(extra_idx) do
                        local ok3, v = pcall(sdk.to_managed_object, args[base + i])
                        if ok3 and v then extra["arg" .. i .. ":" .. tn] = v end
                    end
                    local ok2, kind = pcall(handle, name, victim, dinfo, extra)
                    if not ok2 then log.warn("[DD2 SimHub] " .. tostring(kind)); kind = nil end
                    table.insert(pending, kind and { kind = kind, dinfo = dinfo } or false)
                end, function(retval)
                    -- damage is calculated inside the call, so read it afterwards
                    local p = table.remove(pending)
                    if p then
                        local ok2, inten = pcall(intensity_for, p.dinfo)
                        emit(p.kind, ok2 and inten or 0.75)
                    end
                    return retval
                end)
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
    c, cfg.monster_fallback = imgui.checkbox("If attacker unknown, count hits on monsters as mine", cfg.monster_fallback); changed = changed or c
    c, cfg.damage_full_scale = imgui.drag_float("Damage for 100% strength", cfg.damage_full_scale, 5, 10, 5000); changed = changed or c
    c, cfg.min_intensity = imgui.drag_float("Minimum strength", cfg.min_intensity, 0.01, 0, 1); changed = changed or c
    c, cfg.cooldown_ms = imgui.drag_float("Same-target cooldown (ms)", cfg.cooldown_ms, 1, 0, 500); changed = changed or c
    if changed then json.dump_file(CFG_FILE, cfg) end
    if imgui.button("Send test pulse") then emit("dealt", 1.0) end
    imgui.same_line()
    if imgui.button("Reset debug log") then debug_hits = {} end

    imgui.text(string.format("Sent  dealt:%d  taken:%d  other:%d   filtered:%d   last:%s",
        stats.dealt, stats.taken, stats.other, stats.skipped, stats.last))
    imgui.text("Last detected via: " .. last_how)
    imgui.text(string.format("Attacker sources found: %d fields, %d getters    debug hits: %d/%d",
        #obj_fields, #attacker_getters, #debug_hits, debug_max))
    if imgui.tree_node("Hooked methods (fire counts)") then
        for k, v in pairs(hooked) do imgui.text(k .. "  " .. v) end
        imgui.tree_pop()
    end
    imgui.tree_pop()
end)

-- write a default config so the JSON loader stops complaining
if not pcall(function() local x = json.load_file(CFG_FILE); assert(type(x) == "table") end) then
    json.dump_file(CFG_FILE, cfg)
end

log.info(string.format("[DD2 SimHub] v3 loaded; hooks=%d objFields=%d getters=%d damage=%s",
    hook_n, #obj_fields, #attacker_getters, tostring(damage_field)))
