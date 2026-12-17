-- :Avamux <command …> runs an avamux command, as `avamux <command …>` does on the command line, and shows what it prints.
if vim.g.loaded_avamux or not vim.g.avamux then return end
vim.g.loaded_avamux = true

local function show(result)
  if result == nil or result == vim.NIL then return end
  if type(result) == "string" then
    vim.api.nvim_echo({ { result } }, true, {})
  else
    vim.api.nvim_echo({ { vim.inspect(result) } }, true, {})
  end
end

vim.api.nvim_create_user_command("Avamux", function(opts)
  local ok, res = pcall(require("avamux").command, opts.fargs)
  if ok then show(res) else vim.notify("avamux: " .. tostring(res), vim.log.levels.ERROR) end
end, {
  nargs = "+",
  desc = "Run an avamux command (as on the command line)",
  complete = function(arglead, cmdline)
    local ok, res = pcall(require("avamux").request, "avamux_complete", cmdline:gsub("^%s*%S+%s*", ""), arglead)
    return ok and type(res) == "table" and res or {}
  end,
})

-- Files read from disk go on avamux's recent list, to open in avim again (Settings → avim: "Files opened go on Recent").
vim.api.nvim_create_autocmd("BufReadPost", {
  group = vim.api.nvim_create_augroup("avamux_recent", { clear = true }),
  callback = function(ev)
    local g = vim.g.avamux
    if type(g) ~= "table" or g.recent == false or vim.bo[ev.buf].buftype ~= "" then return end
    local m = package.loaded["avamux"]
    if m and m.opening then return end
    local file = vim.api.nvim_buf_get_name(ev.buf)
    if file == "" or vim.fn.filereadable(file) == 0 then return end
    pcall(require("avamux").run, "recent", "add", vim.fn.fnamemodify(file, ":p"), "--as", "avim")
  end,
})

-- avamux's theme as the colours (Settings → avim → Colours), once the config has had its say.
vim.api.nvim_create_autocmd("VimEnter", {
  group = vim.api.nvim_create_augroup("avamux_theme", { clear = true }),
  once = true,
  callback = function()
    local g = vim.g.avamux
    if type(g) ~= "table" or g.scheme ~= "avamux" then return end
    vim.schedule(function() pcall(require("avamux").theme) end)
  end,
})
