# Lua shims avim can load into nvim

`hologram/` is hologram.nvim (MIT, see `hologram/LICENSE`; the fork pets.nvim uses, giusgad/hologram.nvim) with
three changes: images are shown with `vim.ui.img` when nvim has it (so GUIs that support nvim's image events show
them), terminal codes are written with `nvim_ui_send`, and the cell size comes from `CSI 16t` when stdout is not a
terminal. With the "hologram.nvim shim" setting on, avim registers these modules in `package.preload` before nvim
reads its config, so they are used in place of an installed hologram.nvim.

The files are embedded in the plugin and written to `plugin-data/avim/shims/` when nvim starts.
