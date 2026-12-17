-- avamux's Lua module, loaded in every nvim avim starts (it is first on 'runtimepath').
--
--   vim.g.avamux              set when nvim runs inside avamux: { version = "…", place = "files" | "wiki" | … | "page" }
--   require("avamux").command("wiki", "list")   runs any avamux command (as on the command line) and returns its result
--   :Avamux wiki list         the same from the command line, with completion
--
--   require("avamux").run("recent", "add", path)   the same without waiting for it
--
-- Files read from disk go on avamux's recent list (vim.g.avamux.recent = false stops it).
--
-- The rest binds buffers to text avamux owns (editors in avamux's places: commit messages, fields, files):
-- avamux keeps its copy in step through on_lines, :w hands the text to avamux, and quitting tells avamux how.

local M = {}

local bound = {}    -- buf -> editor id
local applying = {} -- buf -> true while avamux's own change is being made (not echoed back)

local function channel()
  local c = vim.g.avim_channel
  if type(c) ~= "number" or c == 0 then
    error("avamux: this nvim is not connected to avamux (it was not started by avim)", 0)
  end
  return c
end

--- Whether this nvim runs inside avamux and can talk to it.
function M.connected()
  local c = vim.g.avim_channel
  return type(c) == "number" and c ~= 0
end

function M.request(method, ...) return vim.rpcrequest(channel(), method, ...) end
function M.notify(method, ...) vim.rpcnotify(channel(), method, ...) end

--- Runs an avamux command written as on the command line: command("wiki", "read", "Home") or command({ "wiki", "list" }).
--- Returns what it prints, as Lua values (tables for JSON objects and lists). Errors carry avamux's message.
function M.command(...)
  local args = { ... }
  if #args == 1 and type(args[1]) == "table" then args = args[1] end
  return M.request("avamux_command", args)
end

--- Runs an avamux command without waiting for it (nothing comes back; a failure goes to avamux's log).
function M.run(...)
  local args = { ... }
  if #args == 1 and type(args[1]) == "table" then args = args[1] end
  M.notify("avamux_run", args)
end

-- ---- editors ---------------------------------------------------------------------------------------------------

local function notify_lines(id, b, tick, first, last_old, last_new)
  if applying[b] then return end
  local lines = vim.api.nvim_buf_get_lines(b, first, last_new, false)
  vim.rpcnotify(channel(), "avamux_lines", id, tick, first, last_old, lines)
end

--- Binds buffer `buf` to avamux's editor `id`.
function M.bind(buf, id)
  bound[buf] = id
  vim.api.nvim_buf_attach(buf, false, {
    on_lines = function(_, b, tick, first, last_old, last_new)
      if bound[b] ~= id then return true end
      notify_lines(id, b, tick, first, last_old, last_new)
    end,
    on_changedtick = function(_, b, tick)
      if bound[b] ~= id then return true end
      vim.rpcnotify(channel(), "avamux_tick", id, tick)
    end,
    on_reload = function(_, b)
      if bound[b] ~= id then return true end
      vim.rpcnotify(channel(), "avamux_full", id, vim.api.nvim_buf_get_changedtick(b), vim.api.nvim_buf_get_lines(b, 0, -1, false))
    end,
    on_detach = function(_, b) if bound[b] == id then bound[b] = nil end end,
  })
  local group = vim.api.nvim_create_augroup("avamux_editor_" .. buf, { clear = true })
  vim.api.nvim_create_autocmd("BufWriteCmd", {
    group = group,
    buffer = buf,
    callback = function(ev)
      local lines = vim.api.nvim_buf_get_lines(buf, 0, -1, false)
      local name = vim.api.nvim_buf_get_name(buf)
      -- :w other-file writes a copy there, as it would anywhere else.
      if ev.file ~= "" and name ~= "" and vim.fn.fnamemodify(ev.file, ":p") ~= vim.fn.fnamemodify(name, ":p") and not ev.file:match("^avamux://") then
        if vim.fn.writefile(lines, ev.file) ~= 0 then
          vim.notify("avamux: could not write " .. ev.file, vim.log.levels.ERROR)
        end
        return
      end
      local ok, res = pcall(M.request, "avamux_write", id, lines)
      if ok and res == true then
        vim.bo[buf].modified = false
      else
        vim.notify("avamux: not saved: " .. tostring(ok and res or res), vim.log.levels.ERROR)
      end
    end,
  })
end

--- Lets go of a buffer bound to an editor; `wipe` also removes it (avamux keeps the text).
function M.unbind(b, wipe)
  bound[b] = nil
  pcall(vim.api.nvim_del_augroup_by_name, "avamux_editor_" .. b)
  if wipe and vim.api.nvim_buf_is_valid(b) then pcall(vim.api.nvim_buf_delete, b, { force = true }) end
end

--- The selection in the current window (or the cursor), as { first_line, first_byte, last_line, end_byte }: lines
--- from 1, bytes from 0, the end not included.
local function range()
  local mode = vim.fn.mode()
  local cur = vim.api.nvim_win_get_cursor(0)
  if not (mode == "v" or mode == "V" or mode == "\22") then
    return { cur[1], cur[2], cur[1], cur[2] }
  end
  local s, e = vim.fn.getpos("v"), vim.fn.getpos(".")
  if s[2] > e[2] or (s[2] == e[2] and s[3] > e[3]) then s, e = e, s end
  local buf = vim.api.nvim_get_current_buf()
  if mode == "V" then
    local last = vim.api.nvim_buf_get_lines(buf, e[2] - 1, e[2], false)[1] or ""
    return { s[2], 0, e[2], #last }
  end
  local last = vim.api.nvim_buf_get_lines(buf, e[2] - 1, e[2], false)[1] or ""
  local stop = math.min(e[3] - 1, #last)
  -- The last character is included: step over all of its bytes.
  if stop < #last then stop = stop + #vim.fn.strcharpart(last:sub(stop + 1), 0, 1) end
  return { s[2], s[3] - 1, e[2], stop }
end
M.range = range

--- Asks the place to act (EditorRequest.Actions); true when it did.
function M.action(id, name, arg, r)
  local ok, res = pcall(M.request, "avamux_action", id, name, arg or "", r or range())
  if not ok then vim.notify("avamux: " .. tostring(res), vim.log.levels.ERROR) return false end
  return res == true
end

local styles = {
  b = "bold", i = "italic", u = "underline", s = "strikethrough", h = "highlight", c = "code", k = "link",
  ["1"] = "heading1", ["2"] = "heading2", ["3"] = "heading3", ["-"] = "bullet", n = "numbered", x = "task",
  q = "quote", C = "codeblock",
}

--- The lines a command was given (`:'<,'>AvamuxRun`, `:%AvamuxRun`), as a range; nil without one.
local function cmd_range(o)
  if not o or (o.range or 0) == 0 then return nil end
  local last = vim.api.nvim_buf_get_lines(0, o.line2 - 1, o.line2, false)[1] or ""
  return { o.line1, 0, o.line2, #last }
end

local function map_actions(buf, id, actions)
  local has = {}
  for _, a in ipairs(actions or {}) do has[a] = true end
  local function map(modes, lhs, fn, desc) vim.keymap.set(modes, lhs, fn, { buffer = buf, desc = desc, silent = true }) end
  if has.follow then
    for _, key in ipairs({ "gf", "<CR>" }) do
      map("n", key, function()
        if not M.action(id, "follow") then
          vim.api.nvim_feedkeys(vim.api.nvim_replace_termcodes(key, true, false, true), "n", false)
        end
      end, "avamux: follow the link here")
    end
  end
  if has.format then
    for key, style in pairs(styles) do
      map({ "n", "x" }, "<localleader>" .. key, function() M.action(id, "format", style) end, "avamux: " .. style)
    end
    vim.api.nvim_buf_create_user_command(buf, "AvamuxFormat", function(o) M.action(id, "format", o.args, cmd_range(o)) end, {
      nargs = 1, range = true, desc = "Format the selection as markdown",
      complete = function() local l = {} for _, v in pairs(styles) do l[#l + 1] = v end table.sort(l) return l end,
    })
  end
  if has.menu then
    map({ "n", "x" }, "<localleader>m", function() M.action(id, "menu") end, "avamux: the menu (plugins' items)")
    vim.api.nvim_buf_create_user_command(buf, "AvamuxMenu", function() M.action(id, "menu") end, { range = true, desc = "avamux's menu here" })
  end
  if has.send then
    map({ "n", "x", "i" }, "<C-CR>", function() M.action(id, "send") end, "avamux: send")
    vim.api.nvim_buf_create_user_command(buf, "AvamuxSend", function() M.action(id, "send") end, { desc = "Send the message" })
  end
  if has.run then
    map({ "n", "x", "i" }, "<C-CR>", function() M.action(id, "run") end, "avamux: run")
    vim.api.nvim_buf_create_user_command(buf, "AvamuxRun", function(o) M.action(id, "run", nil, cmd_range(o)) end, { range = true, desc = "Run it in avamux" })
  end
end

--- Selects from (first_line, first_byte) to (last_line, last_byte), both included, in the window showing `buf`;
--- with no last position, only moves the cursor there.
function M.select(buf, sl, sc, el, ec)
  local win = vim.fn.bufwinid(buf)
  if win < 0 then return end
  vim.api.nvim_win_call(win, function()
    local mode = vim.fn.mode()
    if mode == "v" or mode == "V" or mode == "\22" then
      vim.api.nvim_feedkeys(vim.api.nvim_replace_termcodes("<Esc>", true, false, true), "nx", false)
    end
    local count = vim.api.nvim_buf_line_count(buf)
    pcall(vim.api.nvim_win_set_cursor, win, { math.min(sl, count), sc })
    if el and el > 0 then
      vim.cmd("normal! v")
      pcall(vim.api.nvim_win_set_cursor, win, { math.min(el, count), ec })
    end
  end)
end

--- Words to complete in `buf` ({ { word, kind }, … }: a database's tables and columns), as its omni completion
--- (Ctrl+X Ctrl+O, or a completion plugin's omni source).
function M.words(buf, words)
  if not vim.api.nvim_buf_is_valid(buf) then return end
  vim.b[buf].avamux_words = words
  vim.bo[buf].omnifunc = "v:lua.require'avamux'.complete"
end

--- The omnifunc of a buffer avamux gave words to: those starting with what is before the cursor (case ignored).
function M.complete(findstart, base)
  if findstart == 1 then
    local line = vim.api.nvim_get_current_line()
    local start = vim.fn.col(".") - 1
    while start > 0 and line:sub(start, start):match("[%w_$]") do start = start - 1 end
    return start
  end
  local out, low = {}, base:lower()
  for _, w in ipairs(vim.b.avamux_words or {}) do
    if w[1]:sub(1, #low):lower() == low then
      out[#out + 1] = { word = w[1], menu = w[2] ~= "" and w[2] or nil, icase = 1, dup = 1 }
    end
  end
  return out
end

--- avamux's theme as nvim's colours. `c` maps avamux's theme tokens (bgEditor, text, accent, …) to "#rrggbb";
--- without it, asks avamux for the theme in use. Returns whether it was applied. avamux calls it when Settings → avim →
--- Colours says so, and again when the theme changes; a config can call it too: require("avamux").theme().
function M.theme(c)
  if c == nil then
    local ok, res = pcall(M.request, "avamux_colors")
    if not ok or type(res) ~= "table" then return false end
    c = res
  end
  local function col(token, fallback) local v = c[token] return type(v) == "string" and v or c[fallback] end
  local bg = col("bgEditor", "bg")
  local n = tonumber((bg or "#000000"):sub(2, 7), 16) or 0
  local r, g, b = math.floor(n / 65536) % 256, math.floor(n / 256) % 256, n % 256
  local light = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255 > 0.5
  vim.o.termguicolors = true
  vim.o.background = light and "light" or "dark"
  vim.cmd("highlight clear")
  if vim.fn.exists("syntax_on") == 1 then vim.cmd("syntax reset") end
  -- There is no colors/avamux file to load again when 'background' is set.
  vim.g.colors_name = nil
  vim.g.avamux_colors = c
  local function hi(group, spec) vim.api.nvim_set_hl(0, group, spec) end
  local text, dim, faint, ghost = col("text"), col("dim"), col("faint"), col("ghost")
  local accent, link, ok, warn, err = col("accent"), col("link"), col("ok"), col("warn"), col("error")
  local purple, cyan, orange = col("purple"), col("cyan"), col("orange")
  local panel, panelHi, cell, cellSel = col("panel"), col("panelHi"), col("cell"), col("cellSel")
  local line, scroll, strong = col("line"), col("scroll"), col("textStrong")

  -- The editor and its frame.
  hi("Normal", { fg = text, bg = bg })
  hi("NormalNC", { fg = text, bg = bg })
  hi("NormalFloat", { fg = text, bg = panel })
  hi("FloatBorder", { fg = line, bg = panel })
  hi("FloatTitle", { fg = strong, bg = panel, bold = true })
  hi("Cursor", { fg = bg, bg = accent })
  hi("CursorLine", { bg = cell })
  hi("CursorColumn", { bg = cell })
  hi("ColorColumn", { bg = cell })
  hi("CursorLineNr", { fg = col("textSoft"), bold = true })
  hi("LineNr", { fg = ghost })
  hi("SignColumn", { bg = bg })
  hi("FoldColumn", { fg = ghost, bg = bg })
  hi("Folded", { fg = dim, bg = cell })
  hi("NonText", { fg = ghost })
  hi("Whitespace", { fg = ghost })
  hi("EndOfBuffer", { fg = ghost })
  hi("SpecialKey", { fg = ghost })
  hi("Conceal", { fg = dim })
  hi("Visual", { bg = cellSel })
  hi("VisualNOS", { bg = cellSel })
  hi("Search", { fg = bg, bg = warn })
  hi("CurSearch", { fg = col("onAccent"), bg = accent, bold = true })
  hi("IncSearch", { fg = col("onAccent"), bg = accent })
  hi("Substitute", { fg = bg, bg = orange })
  hi("MatchParen", { bg = panelHi, bold = true })
  hi("WinSeparator", { fg = line })
  hi("VertSplit", { fg = line })
  hi("StatusLine", { fg = text, bg = panel })
  hi("StatusLineNC", { fg = dim, bg = col("bgSide") })
  hi("TabLine", { fg = dim, bg = col("bgSide") })
  hi("TabLineSel", { fg = strong, bg = bg, bold = true })
  hi("TabLineFill", { bg = col("bgDeep") })
  hi("WinBar", { fg = text, bg = bg, bold = true })
  hi("WinBarNC", { fg = dim, bg = bg })
  hi("Pmenu", { fg = text, bg = panel })
  hi("PmenuSel", { fg = strong, bg = cellSel })
  hi("PmenuSbar", { bg = panel })
  hi("PmenuThumb", { bg = scroll })
  hi("PmenuKind", { fg = purple, bg = panel })
  hi("PmenuExtra", { fg = dim, bg = panel })
  hi("WildMenu", { fg = strong, bg = cellSel })
  hi("QuickFixLine", { bg = cellSel })
  hi("Title", { fg = accent, bold = true })
  hi("Directory", { fg = accent })
  hi("ErrorMsg", { fg = err })
  hi("WarningMsg", { fg = warn })
  hi("MoreMsg", { fg = ok })
  hi("ModeMsg", { fg = dim, bold = true })
  hi("Question", { fg = ok })
  hi("SpellBad", { undercurl = true, sp = err })
  hi("SpellCap", { undercurl = true, sp = warn })
  hi("SpellLocal", { undercurl = true, sp = cyan })
  hi("SpellRare", { undercurl = true, sp = purple })

  -- Code.
  hi("Comment", { fg = faint, italic = true })
  hi("Constant", { fg = orange })
  hi("String", { fg = ok })
  hi("Character", { fg = ok })
  hi("Number", { fg = orange })
  hi("Boolean", { fg = orange })
  hi("Float", { fg = orange })
  hi("Identifier", { fg = text })
  hi("Function", { fg = accent })
  hi("Statement", { fg = purple })
  hi("Keyword", { fg = purple })
  hi("Conditional", { fg = purple })
  hi("Repeat", { fg = purple })
  hi("Operator", { fg = col("textSoft") })
  hi("Exception", { fg = purple })
  hi("PreProc", { fg = cyan })
  hi("Type", { fg = warn })
  hi("StorageClass", { fg = purple })
  hi("Structure", { fg = warn })
  hi("Special", { fg = cyan })
  hi("Delimiter", { fg = dim })
  hi("Underlined", { fg = link, underline = true })
  hi("Error", { fg = err })
  hi("Todo", { fg = warn, bold = true })
  hi("Added", { fg = ok })
  hi("Removed", { fg = err })
  hi("Changed", { fg = warn })
  hi("DiagnosticError", { fg = err })
  hi("DiagnosticWarn", { fg = warn })
  hi("DiagnosticInfo", { fg = accent })
  hi("DiagnosticHint", { fg = cyan })
  hi("DiagnosticOk", { fg = ok })
  hi("DiagnosticUnderlineError", { undercurl = true, sp = err })
  hi("DiagnosticUnderlineWarn", { undercurl = true, sp = warn })
  hi("DiagnosticUnderlineInfo", { undercurl = true, sp = accent })
  hi("DiagnosticUnderlineHint", { undercurl = true, sp = cyan })

  -- Markdown, as the wiki shows it.
  hi("@markup.heading", { fg = accent, bold = true })
  hi("@markup.strong", { fg = strong, bold = true })
  hi("@markup.italic", { italic = true })
  hi("@markup.strikethrough", { strikethrough = true })
  hi("@markup.underline", { underline = true })
  hi("@markup.link", { fg = link })
  hi("@markup.link.label", { fg = link })
  hi("@markup.link.url", { fg = link, underline = true })
  hi("@markup.raw", { fg = col("textCode"), bg = cell })
  hi("@markup.quote", { fg = dim, italic = true })
  hi("@markup.list", { fg = accent })
  hi("@markup.list.checked", { fg = ok })
  hi("@markup.list.unchecked", { fg = dim })
  for level = 1, 6 do hi("@markup.heading." .. level, { link = "@markup.heading" }) end
  hi("markdownH1", { link = "@markup.heading" })
  hi("markdownH2", { link = "@markup.heading" })
  hi("markdownH3", { link = "@markup.heading" })
  hi("markdownBold", { link = "@markup.strong" })
  hi("markdownItalic", { link = "@markup.italic" })
  hi("markdownCode", { link = "@markup.raw" })
  hi("markdownLinkText", { link = "@markup.link" })
  hi("markdownUrl", { link = "@markup.link.url" })

  -- Diffs and commit messages, as the Repositories page shows them.
  hi("DiffAdd", { bg = col("addBg") })
  hi("DiffDelete", { fg = err, bg = col("delBg") })
  hi("DiffChange", { bg = col("hunkBg") })
  hi("DiffText", { bg = cellSel, bold = true })
  hi("diffAdded", { fg = ok })
  hi("diffRemoved", { fg = err })
  hi("diffChanged", { fg = warn })
  hi("diffLine", { fg = cyan })
  hi("diffFile", { fg = strong, bold = true })
  hi("@diff.plus", { fg = ok })
  hi("@diff.minus", { fg = err })
  hi("@diff.delta", { fg = warn })
  hi("gitcommitSummary", { fg = strong, bold = true })
  hi("gitcommitOverflow", { fg = err })
  hi("gitcommitComment", { fg = faint, italic = true })
  hi("gitcommitBranch", { fg = purple })
  hi("gitcommitHeader", { fg = dim })
  hi("gitcommitSelectedType", { fg = ok })
  hi("gitcommitSelectedFile", { fg = ok })
  hi("gitcommitDiscardedType", { fg = err })
  hi("gitcommitDiscardedFile", { fg = err })
  hi("gitcommitUntrackedFile", { fg = warn })

  -- The terminal's colours.
  vim.g.terminal_color_0 = col("bgDeep")
  vim.g.terminal_color_1, vim.g.terminal_color_9 = err, col("errorHi")
  vim.g.terminal_color_2, vim.g.terminal_color_10 = ok, col("okHi")
  vim.g.terminal_color_3, vim.g.terminal_color_11 = warn, warn
  vim.g.terminal_color_4, vim.g.terminal_color_12 = accent, link
  vim.g.terminal_color_5, vim.g.terminal_color_13 = purple, purple
  vim.g.terminal_color_6, vim.g.terminal_color_14 = cyan, cyan
  vim.g.terminal_color_7, vim.g.terminal_color_15 = text, strong
  vim.g.terminal_color_8 = ghost
  pcall(vim.api.nvim_exec_autocmds, "ColorScheme", { pattern = "avamux", modeline = false })
  return true
end

--- Puts line `top` at the top of the window showing `buf`.
function M.scroll(buf, top)
  local win = vim.fn.bufwinid(buf)
  if win < 0 then return end
  vim.api.nvim_win_call(win, function()
    local view = vim.fn.winsaveview()
    view.topline = math.max(1, math.min(top, vim.api.nvim_buf_line_count(buf)))
    if view.lnum < view.topline then view.lnum = view.topline end
    vim.fn.winrestview(view)
  end)
end

local last_view = {}
local function report_view()
  if not M.connected() then return end
  local b = vim.api.nvim_get_current_buf()
  local id = bound[b]
  if not id then return end
  local top, line = vim.fn.line("w0"), vim.fn.line(".")
  local was = last_view[b]
  if was and was[1] == top and was[2] == line then return end
  last_view[b] = { top, line }
  vim.rpcnotify(channel(), "avamux_view", id, top, line)
end
vim.api.nvim_create_autocmd({ "WinScrolled", "CursorMoved", "CursorMovedI", "BufWinEnter" }, {
  group = vim.api.nvim_create_augroup("avamux_view", { clear = true }),
  callback = report_view,
})

--- Opens the text avamux edits in the current window. `o`:
---   lines, path (a real file: the buffer is that file, so language servers and file-type plugins treat it as such;
---   avamux still does the writing), name (no file: shown as avamux://<name>), filetype (a type or an extension),
---   readonly, line, insert.
--- Returns the buffer's changedtick once it is set up.
function M.open(id, o)
  -- nil inside a table sent over RPC arrives as vim.NIL, which is true in Lua.
  for k, v in pairs(o) do if v == vim.NIL then o[k] = nil end end
  -- The editor moved on to other text (another page): the buffer it had goes.
  for b, bid in pairs(bound) do
    if bid == id then M.unbind(b, true) end
  end
  local buf
  if o.path and o.path ~= "" then
    -- The place notes its own file in Recent; BufReadPost leaves it alone.
    M.opening = true
    local ok, err = pcall(vim.cmd, "noswapfile keepalt edit " .. vim.fn.fnameescape(o.path))
    M.opening = false
    if not ok then error(err, 0) end
    buf = vim.api.nvim_get_current_buf()
    vim.bo[buf].swapfile = false
  else
    local cur = vim.api.nvim_get_current_buf()
    local empty = vim.api.nvim_buf_get_name(cur) == "" and not vim.bo[cur].modified
      and vim.api.nvim_buf_line_count(cur) == 1 and vim.api.nvim_buf_get_lines(cur, 0, 1, false)[1] == ""
    buf = empty and cur or vim.api.nvim_create_buf(true, false)
    vim.bo[buf].swapfile = false
    vim.bo[buf].buftype = "acwrite"
    vim.api.nvim_buf_set_name(buf, "avamux://" .. (o.name or ("edit-" .. id)))
    vim.api.nvim_set_current_buf(buf)
  end
  local disk = vim.api.nvim_buf_get_lines(buf, 0, -1, false)
  local same = #disk == #o.lines
  if same then for i = 1, #disk do if disk[i] ~= o.lines[i] then same = false break end end end
  if not same then
    vim.bo[buf].modifiable = true
    vim.api.nvim_buf_set_lines(buf, 0, -1, false, o.lines)
  end
  -- Unsaved text that avamux carries over counts as modified; text equal to the file does not.
  vim.bo[buf].modified = (o.modified == true) or (not same and o.path ~= nil and o.path ~= "")
  if o.filetype and o.filetype ~= "" then
    local ft = vim.filetype.match({ filename = "avamux." .. o.filetype }) or o.filetype
    if vim.bo[buf].filetype ~= ft then vim.bo[buf].filetype = ft end
  elseif (not o.path or o.path == "") and vim.bo[buf].filetype == "" then
    vim.bo[buf].filetype = "text"
  end
  if o.readonly then
    vim.bo[buf].modifiable = false
    vim.bo[buf].readonly = true
  end
  M.bind(buf, id)
  map_actions(buf, id, o.actions)
  if o.line and o.line > 0 then
    pcall(vim.api.nvim_win_set_cursor, 0, { math.min(o.line, vim.api.nvim_buf_line_count(buf)), 0 })
    vim.cmd("normal! zz")
  end
  if o.insert and not o.readonly then vim.cmd("startinsert") end
  return { buf, vim.api.nvim_buf_get_changedtick(buf) }
end

local function with_applying(buf, fn)
  local was = vim.bo[buf].modifiable
  vim.bo[buf].modifiable = true
  applying[buf] = true
  local ok, err = pcall(fn)
  applying[buf] = nil
  vim.bo[buf].modifiable = was
  if not ok then error(err, 0) end
end

local function keep_cursors(buf, fn)
  local saved = {}
  for _, win in ipairs(vim.fn.win_findbuf(buf)) do saved[win] = vim.api.nvim_win_get_cursor(win) end
  fn()
  local count = vim.api.nvim_buf_line_count(buf)
  for win, pos in pairs(saved) do
    if vim.api.nvim_win_is_valid(win) then
      local row = math.min(pos[1], count)
      local len = #(vim.api.nvim_buf_get_lines(buf, row - 1, row, false)[1] or "")
      pcall(vim.api.nvim_win_set_cursor, win, { row, math.min(pos[2], math.max(len - 1, 0)) })
    end
  end
end

--- avamux's change: lines [first, last) become `lines`, if the buffer is still at `tick` (-1: replace everything
--- with `all`). Tells avamux the outcome as a notification, so it arrives in order with the user's edits.
function M.apply(id, buf, seq, tick, first, last, lines, all)
  if not vim.api.nvim_buf_is_valid(buf) then return end
  if tick >= 0 and vim.api.nvim_buf_get_changedtick(buf) ~= tick then
    vim.rpcnotify(channel(), "avamux_refused", id, seq)
    return
  end
  local was_modified = vim.bo[buf].modified
  with_applying(buf, function()
    keep_cursors(buf, function()
      if tick >= 0 then
        vim.api.nvim_buf_set_lines(buf, first, last, false, lines)
      else
        vim.api.nvim_buf_set_lines(buf, 0, -1, false, all)
      end
    end)
  end)
  vim.bo[buf].modified = was_modified or vim.bo[buf].modified
  vim.rpcnotify(channel(), "avamux_applied", id, seq, vim.api.nvim_buf_get_changedtick(buf))
end

--- The buffer counts as saved (avamux saved it its own way).
function M.mark_saved(buf)
  if vim.api.nvim_buf_is_valid(buf) then vim.bo[buf].modified = false end
end

--- The selected text in `buf` (visual mode), or "".
function M.selection(buf)
  if vim.api.nvim_get_current_buf() ~= buf then return "" end
  local mode = vim.fn.mode()
  if not (mode == "v" or mode == "V" or mode == "\22") then return "" end
  local ok, region = pcall(vim.fn.getregion, vim.fn.getpos("v"), vim.fn.getpos("."), { type = mode })
  return ok and table.concat(region, "\n") or ""
end

--- Replaces the selection (or inserts at the cursor) with `text`, as one undo step; leaves visual mode.
function M.replace_selection(buf, text)
  if vim.api.nvim_get_current_buf() ~= buf then return end
  local lines = vim.split(text, "\n", { plain = true })
  local mode = vim.fn.mode()
  if mode == "v" or mode == "V" or mode == "\22" then
    local s, e = vim.fn.getpos("v"), vim.fn.getpos(".")
    if s[2] > e[2] or (s[2] == e[2] and s[3] > e[3]) then s, e = e, s end
    local sr, sc, er, ec = s[2] - 1, s[3] - 1, e[2] - 1, e[3]
    if mode == "V" then
      sc = 0
      ec = #(vim.api.nvim_buf_get_lines(buf, er, er + 1, false)[1] or "")
    else
      local last = vim.api.nvim_buf_get_lines(buf, er, er + 1, false)[1] or ""
      ec = math.min(ec, #last)
    end
    vim.api.nvim_feedkeys(vim.api.nvim_replace_termcodes("<Esc>", true, false, true), "nx", false)
    vim.api.nvim_buf_set_text(buf, sr, sc, er, ec, lines)
  else
    local row, col = unpack(vim.api.nvim_win_get_cursor(0))
    vim.api.nvim_buf_set_text(buf, row - 1, col, row - 1, col, lines)
  end
end

vim.api.nvim_create_autocmd("VimLeavePre", {
  group = vim.api.nvim_create_augroup("avamux_leave", { clear = true }),
  callback = function()
    if not M.connected() then return end
    local code = tonumber(vim.v.exiting) or 0
    for b, id in pairs(bound) do
      local modified = vim.api.nvim_buf_is_valid(b) and vim.bo[b].modified or false
      pcall(M.request, "avamux_leave", id, code, modified)
    end
  end,
})

return M
