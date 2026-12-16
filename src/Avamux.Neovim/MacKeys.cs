namespace Avamux.Neovim;

/// <summary>What a Mac user expects of a GUI's Cmd keys, for nvim.</summary>
public static class MacKeys
{
    /// <summary>
    /// On macOS, Cmd+C, Cmd+X, Cmd+V and Cmd+A do what they do in every Mac app, unless the config maps them
    /// (checked once it has run). Pasting goes through nvim's own paste, so it works in every mode.
    /// </summary>
    public const string Lua = """
        local function setup()
          local function free(mode, lhs) return vim.fn.maparg(lhs, mode) == '' end
          local function map(modes, lhs, rhs, desc)
            for _, m in ipairs(modes) do
              if free(m, lhs) then vim.keymap.set(m, lhs, rhs, { desc = desc .. ' (avim)' }) end
            end
          end
          map({ 'x' }, '<D-c>', '"+y', 'Copy')
          map({ 'x' }, '<D-x>', '"+d', 'Cut')
          map({ 'n', 'x', 'i', 'c', 't' }, '<D-v>', function() vim.api.nvim_paste(vim.fn.getreg('+'), true, -1) end, 'Paste')
          map({ 'n', 'x' }, '<D-a>', 'ggVG', 'Select all')
        end
        if vim.v.vim_did_enter == 1 then setup() else vim.api.nvim_create_autocmd('VimEnter', { once = true, callback = setup }) end
        """;
}
