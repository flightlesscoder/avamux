local state = {}

state.cell_size = {
    x = 0,
    y = 0,
}

state.screen_size = {
    x = 0,
    y = 0,
    cols = 0,
    rows = 0,
}

local ffi_defined = false

-- The cell size in pixels from the terminal on fd 1, or nil when fd 1 is not a terminal (nvim --embed, a GUI).
local function ioctl_size()
    local ok, sz = pcall(function()
        local ffi = require('ffi')
        if not ffi_defined then
            ffi.cdef[[
                typedef struct {
                    unsigned short row;
                    unsigned short col;
                    unsigned short xpixel;
                    unsigned short ypixel;
                } winsize;

                int ioctl(int, int, ...);
            ]]
            ffi_defined = true
        end

        local TIOCGWINSZ = nil
        if vim.fn.has('linux') == 1 then
            TIOCGWINSZ = 0x5413
        elseif vim.fn.has('mac') == 1 or vim.fn.has('bsd') == 1 then
            TIOCGWINSZ = 0x40087468
        end
        if TIOCGWINSZ == nil then return nil end

        local sz = ffi.new("winsize")
        if ffi.C.ioctl(1, TIOCGWINSZ, sz) ~= 0 or sz.col == 0 or sz.row == 0 or sz.xpixel == 0 then
            return nil
        end
        return { x = sz.xpixel, y = sz.ypixel, cols = sz.col, rows = sz.row }
    end)
    return ok and sz or nil
end

-- Asks the UI's terminal for its cell size in pixels (CSI 16t, answered with CSI 6;height;width t).
local function query_cell_size()
    if not (vim.tty and vim.tty.request and vim.api.nvim_ui_send) then return nil end
    local w, h
    vim.tty.request('\27[16t', { timeout = 500 }, function(resp)
        local hh, ww = resp:match('^\27%[6;(%d+);(%d+)t')
        if hh then
            h, w = tonumber(hh), tonumber(ww)
            return true
        end
    end)
    vim.wait(600, function() return w ~= nil end, 10)
    if w and w > 0 and h and h > 0 then return w, h end
    return nil
end

function state.update_cell_size()
    local sz = ioctl_size()
    if sz then
        state.screen_size.x = sz.x
        state.screen_size.y = sz.y
        state.screen_size.cols = sz.cols
        state.screen_size.rows = sz.rows
        state.cell_size.x = sz.x / sz.cols
        state.cell_size.y = sz.y / sz.rows
        return
    end

    -- Not a terminal on fd 1: ask the UI, else assume 10x20.
    local w, h = query_cell_size()
    w, h = w or 10, h or 20
    state.cell_size.x = w
    state.cell_size.y = h
    state.screen_size.cols = vim.o.columns
    state.screen_size.rows = vim.o.lines
    state.screen_size.x = vim.o.columns * w
    state.screen_size.y = vim.o.lines * h
end

return state
