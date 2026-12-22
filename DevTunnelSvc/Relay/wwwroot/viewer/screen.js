import { Ghostty, InputHandler, CellFlags } from '/vendor/ghostty-0.4.0/ghostty-web.js';

// The VT engine owns escape sequences and history. Avalonia draws runs of cells,
// not a second canvas or a copy of the framebuffer.
function paintRuns(vt, cols, rows, offset, selection) {
    vt.update();
    const cells = vt.getViewport();
    const cursor = vt.getCursor();
    const history = vt.getScrollbackLength();
    const runs = [];
    const rgb = (r, g, b) => (r << 16) | (g << 8) | b;
    for (let y = 0; y < rows; y++) {
        const row = y - offset;
        const line = row < 0 ? vt.getScrollbackLine(history + row) : null;
        let run;
        for (let x = 0; x < cols; x++) {
            const cell = row < 0 ? line?.[x] : cells[row * cols + x];
            if (!cell || !cell.width) continue;
            const style = cell.flags;
            let ink = rgb(cell.fg_r, cell.fg_g, cell.fg_b);
            let paper = rgb(cell.bg_r, cell.bg_g, cell.bg_b);
            if (style & CellFlags.INVERSE) [ink, paper] = [paper, ink];
            if (style & CellFlags.FAINT) ink = (ink & 0xfefefe) >>> 1;
            if (selection.includes(y * cols + x)) paper = 0x284f87;
            if (cursor.visible && row === cursor.y && x === cursor.x) [ink, paper] = [paper, 0xc6d8ef];
            const text = glyph(vt, cell, history, row, x);
            const isolated = cell.width !== 1 || text.length !== 1;
            if (!run || isolated || run.style !== style || run.ink !== ink || run.paper !== paper || run.x + run.cells !== x) {
                run = { x, y, cells: 0, text: '', ink, paper, style };
                runs.push(run);
            }
            run.cells += cell.width;
            run.text += text;
            if (isolated) run = null;
        }
    }
    vt.markClean();
    return runs;
}

function glyph(vt, cell, history, row, column) {
    if (cell.flags & CellFlags.INVISIBLE) return ' ';
    if (!cell.grapheme_len) return String.fromCodePoint(cell.codepoint || 32);
    return row < 0 ? vt.getScrollbackGraphemeString(history + row, column) : vt.getGraphemeString(row, column);
}

export async function createScreen() {
    const ghostty = await Ghostty.load('/vendor/ghostty-0.4.0/ghostty-vt.wasm');
    const output = document.querySelector('#app');
    const input = document.querySelector('#terminal textarea');
    const vt = ghostty.createTerminal(80, 24, { scrollbackLimit: 5000 });
    const lifetime = new AbortController();
    const options = { signal: lifetime.signal };
    let offset = 0, cols = 80, rows = 24, width, height, top = 0;
    let paint, scale, send, resize, frame, keyboard;
    let anchor = -1, end = -1, selecting, selectable = false;
    const selection = {
        includes: index => index >= Math.min(anchor, end) && index <= Math.max(anchor, end)
    };
    function clear() { anchor = end = -1; selecting = undefined; }
    function invalidate() {
        if (paint && !frame) frame = requestAnimationFrame(() => {
            frame = 0;
            const runs = paintRuns(vt, cols, rows, offset, selection);
            paint(JSON.stringify(runs));
        });
    }
    function cellAt(e) {
        const box = output.getBoundingClientRect();
        const x = Math.min(cols - 1, Math.max(0, Math.floor((e.clientX - box.left) / width)));
        const y = Math.min(rows - 1, Math.max(0, Math.floor((e.clientY - box.top - top) / height)));
        return y * cols + x;
    }
    // Avalonia also captures #app for toolbar clicks. Only a drag started in the terminal can change its selection.
    output.addEventListener('pointerdown', e => {
        if (e.button !== 0 || !selectable || selecting !== undefined || e.clientY < output.getBoundingClientRect().top + top) return;
        output.setPointerCapture(e.pointerId);
        selecting = e.pointerId;
        anchor = end = cellAt(e);
        if (keyboard) input.focus({ preventScroll: true });
        invalidate();
    }, options);
    output.addEventListener('pointermove', e => {
        if (selecting !== e.pointerId) return;
        end = cellAt(e);
        invalidate();
    }, options);
    output.addEventListener('pointerup', e => {
        if (selecting !== e.pointerId) return;
        selecting = undefined;
        if (anchor === end) clear();
        if (keyboard) input.focus({ preventScroll: true });
        invalidate();
    }, options);
    output.addEventListener('lostpointercapture', e => {
        if (selecting === e.pointerId) selecting = undefined;
    }, options);
    output.addEventListener('wheel', e => {
        e.preventDefault();
        e.stopPropagation();
        if (vt.isAlternateScreen()) {
            // Pagers and full-screen editors scroll using cursor keys, not local history.
            const delta = e.deltaMode === WheelEvent.DOM_DELTA_PIXEL ? e.deltaY / 33 : e.deltaY;
            const count = Math.min(5, Math.round(Math.abs(delta)));
            const prefix = vt.getMode(1, false) ? '\x1bO' : '\x1b[';
            if (count) send?.((prefix + (delta < 0 ? 'A' : 'B')).repeat(count));
            return;
        }
        offset = Math.min(vt.getScrollbackLength(), Math.max(0, offset - Math.sign(e.deltaY) * 3));
        clear();
        invalidate();
    }, { ...options, passive: false, capture: true });

    function paste(text) {
        if (!text) return;
        send?.(vt.hasBracketedPaste() ? `\x1b[200~${text.replaceAll('\x1b', '')}\x1b[201~` : text);
        input.focus();
    }
    input.addEventListener('paste', e => {
        e.preventDefault();
        e.stopImmediatePropagation();
        paste(e.clipboardData?.getData('text/plain'));
    }, options);

    return {
        get cols() { return cols; },
        get rows() { return rows; },
        get top() { return top; },
        attach(draw, zoom) { paint = draw; scale = zoom; },
        fit(columns, lines, cellWidth, cellHeight, surfaceHeight) {
            top = output.clientHeight - surfaceHeight;
            width = cellWidth;
            height = cellHeight;
            if (cols !== columns || rows !== lines) {
                cols = columns;
                rows = lines;
                vt.resize(cols, rows);
                resize?.(rows, cols);
                offset = 0;
                clear();
            }
            invalidate();
        },
        zoom(value) { scale(value); input.focus(); },
        ready(write, changeSize) {
            selectable = true;
            send = write;
            resize = changeSize;
            keyboard = new InputHandler(ghostty, input, text => {
                offset = 0;
                clear();
                invalidate();
                send(text);
            }, () => {}, undefined, undefined, mode => vt.getMode(mode, false));
            input.focus();
        },
        write(bytes) {
            if (lifetime.signal.aborted) return;
            vt.write(bytes);
            for (let response; (response = vt.readResponse());) send?.(response);
            if (vt.isAlternateScreen()) offset = 0;
            offset = Math.min(offset, vt.getScrollbackLength());
            invalidate();
        },
        selection() {
            if (anchor < 0) return '';
            const lines = new Map();
            for (const run of paintRuns(vt, cols, rows, offset, selection)) {
                const first = run.y * cols + run.x;
                if (!selection.includes(first)) continue;
                lines.set(run.y, (lines.get(run.y) ?? '') + run.text);
            }
            return [...lines.values()].map(line => line.trimEnd()).join('\n');
        },
        paste,
        detach() {
            keyboard?.dispose();
            keyboard = undefined;
            send = resize = undefined;
        },
        dispose() {
            lifetime.abort();
            keyboard?.dispose();
            cancelAnimationFrame(frame);
            paint = undefined;
            vt.free();
        }
    };
}
