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
