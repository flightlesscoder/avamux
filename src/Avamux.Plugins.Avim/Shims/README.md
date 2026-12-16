# Lua shims avim can load into nvim

`hologram/` is hologram.nvim (MIT, see `hologram/LICENSE`; the fork pets.nvim uses, giusgad/hologram.nvim) with
these changes, which are also on the `ui-img` branch of https://github.com/flightlesscoder/hologram.nvim:

- Terminal codes are written with `nvim_ui_send` (nvim 0.12+), which reaches the UI's terminal, or a GUI that reads
  terminal output, also when nvim's own stdout is not a terminal.
- The cell size comes from `CSI 16t` when stdout is not a terminal, instead of an assert.
- When a UI takes images as events (`ext_images`, neovim PR #41287), images are shown with `vim.ui.img`, the only
  way there. Otherwise hologram keeps sending kitty codes itself: nvim 0.13's `vim.ui.img` makes kitty image ids
  exactly as snacks.nvim does (same base, both counters start at 30), so with both in use their pictures would
  overwrite each other. `vim.g.hologram_use_ui_img = true` or `false` decides for good.
- Cursor positioning uses `CSI row;col H` (it was `row:col`). With the "hologram.nvim shim" setting on, avim registers these modules in `package.preload` before nvim
reads its config, so they are used in place of an installed hologram.nvim.

The files are embedded in the plugin and written to `plugin-data/avim/shims/` when nvim starts.
