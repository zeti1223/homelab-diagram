// Browser side of the editor: pan/zoom, pointer forwarding (one .NET call per frame),
// keyboard, palette drops, files, IndexedDB autosave, PNG export and the local server heartbeat.

let view = { x: 40, y: 40, k: 0.6 };
let svg, viewport, dotnet;
let drag = null;            // {pointerId, mode: 'pan'|'net', sx, sy, vx, vy, moved}
let pending = null;         // last pointer position waiting for the next animation frame
let spaceDown = false;
// when Ctrl/Cmd+V was last pressed: only a paste right after it goes onto the canvas (a middle click on Linux pastes too)
let pasteKeyAt = 0;

function apply() {
  viewport.setAttribute('transform', `translate(${view.x},${view.y}) scale(${view.k})`);
  svg.style.setProperty('--zoom', view.k);
  svg.style.backgroundPosition = `${view.x}px ${view.y}px`;
  svg.style.backgroundSize = `${24 * view.k}px ${24 * view.k}px`;
}

let viewTimer = 0;
function reportView() {
  clearTimeout(viewTimer);
  viewTimer = setTimeout(() => dotnet.invokeMethodAsync('OnViewChanged', view.k), 80);
}

function toDiagram(clientX, clientY) {
  const r = svg.getBoundingClientRect();
  return { x: (clientX - r.left - view.x) / view.k, y: (clientY - r.top - view.y) / view.k };
}

function isBackground(target) {
  return target === svg || target.classList?.contains('canvas-bg');
}

// inputs that hold typed text; every other input (checkbox, radio, range, colour, file) is a control without text
const TEXT_INPUTS = new Set(['text', 'search', 'email', 'url', 'tel', 'password', 'number', 'date', 'datetime-local', 'month', 'time', 'week']);

/** A field with text: the browser's own keys (its text undo, select all, copy) work there. */
function isTyping(e) {
  const t = e.target;
  return !!t && (t.tagName === 'TEXTAREA' || t.isContentEditable || (t.tagName === 'INPUT' && TEXT_INPUTS.has(t.type)));
}

/** A control without text (a list, checkbox, radio, slider, colour): it keeps its own keys, the editor gets undo, redo, save and find. */
function isChoice(e) {
  const t = e.target;
  return !!t && (t.tagName === 'SELECT' || (t.tagName === 'INPUT' && !TEXT_INPUTS.has(t.type)));
}

export function init(svgEl, viewportEl, dotnetRef) {
  svg = svgEl;
  viewport = viewportEl;
  dotnet = dotnetRef;
  apply();
  // for scripted tests: diagram ↔ screen coordinates
  window.homelabDiagram = {
    view: () => ({ ...view }),
    toScreen: (x, y) => { const r = svg.getBoundingClientRect(); return { x: r.left + view.x + x * view.k, y: r.top + view.y + y * view.k }; },
  };

  svg.addEventListener('wheel', e => {
    e.preventDefault();
    if (e.ctrlKey || e.metaKey) {
      const r = svg.getBoundingClientRect();
      const mx = e.clientX - r.left, my = e.clientY - r.top;
      // a mouse wheel notch (deltaY 100–200, or lines/pages) is one ~10 % step; a trackpad pinch sends small
      // deltas (Chromium: about 100 × ln(scale)), which stay proportional, so the canvas follows the fingers
      const dy = e.deltaY * (e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? 800 : 1);
      const step = Math.max(-10, Math.min(10, dy));
      const k = Math.min(4, Math.max(0.1, view.k * Math.exp(-step * 0.01)));
      view.x = mx - (mx - view.x) * (k / view.k);
      view.y = my - (my - view.y) * (k / view.k);
      view.k = k;
    } else {
      view.x -= e.deltaX;
      view.y -= e.deltaY;
    }
    apply();
    reportView();
  }, { passive: false });

  svg.addEventListener('pointerdown', e => {
    if (drag) return;
    svg.focus({ preventScroll: true });
    // pan: middle button, or Space + drag; drag on empty canvas = box select
    const pan = e.button === 1 || (e.button === 0 && spaceDown);
    const box = !pan && e.button === 0 && isBackground(e.target);
    if (e.button !== 0 && !pan) return;
    svg.setPointerCapture(e.pointerId);
    drag = { pointerId: e.pointerId, mode: pan ? 'pan' : box ? 'box' : 'net', sx: e.clientX, sy: e.clientY, vx: view.x, vy: view.y, moved: false,
             add: e.shiftKey || e.ctrlKey || e.metaKey };
    if (pan) {
      svg.classList.add('panning');
      return;
    }
    if (box) return;
    const p = toDiagram(e.clientX, e.clientY);
    const cable = e.target.closest?.('[data-cable]')?.getAttribute('data-cable') ?? null;
    const handle = e.target.closest?.('[data-handle]')?.getAttribute('data-handle') ?? null;
    dotnet.invokeMethodAsync('OnPointerDown', p.x, p.y, e.shiftKey || e.ctrlKey || e.metaKey, e.altKey, cable, handle);
  });

  svg.addEventListener('dblclick', e => {
    const p = toDiagram(e.clientX, e.clientY);
    // the canvas captures the pointer on press, so the event's target is the canvas: look at what is under the pointer
    const at = document.elementFromPoint(e.clientX, e.clientY) ?? e.target;
    const cable = at.closest?.('[data-cable]')?.getAttribute('data-cable') ?? null;
    const handle = at.closest?.('[data-handle]')?.getAttribute('data-handle') ?? null;
    dotnet.invokeMethodAsync('OnDoubleClick', p.x, p.y, cable, handle);
  });

  svg.addEventListener('contextmenu', e => {
    e.preventDefault();
    const p = toDiagram(e.clientX, e.clientY);
    const r = svg.getBoundingClientRect();
    const cable = e.target.closest?.('[data-cable]')?.getAttribute('data-cable') ?? null;
    const handle = e.target.closest?.('[data-handle]')?.getAttribute('data-handle') ?? null;
    dotnet.invokeMethodAsync('OnContextMenu', p.x, p.y, e.clientX - r.left, e.clientY - r.top, cable, handle);
  });

  svg.addEventListener('pointerleave', () => { if (!drag) dotnet.invokeMethodAsync('OnHoverEnd'); });

  svg.addEventListener('pointermove', e => {
    if (!drag || e.pointerId !== drag.pointerId) {
      if (!drag) {
        const p = toDiagram(e.clientX, e.clientY);
        hover(p);
      }
      return;
    }
    if (Math.abs(e.clientX - drag.sx) + Math.abs(e.clientY - drag.sy) > 3) drag.moved = true;
    if (drag.mode === 'pan') {
      view.x = drag.vx + e.clientX - drag.sx;
      view.y = drag.vy + e.clientY - drag.sy;
      apply();
      return;
    }
    if (drag.mode === 'box') {
      drawBox(drag.sx, drag.sy, e.clientX, e.clientY);
      return;
    }
    const p = toDiagram(e.clientX, e.clientY);
    const first = pending === null;
    pending = { x: p.x, y: p.y, alt: e.altKey };
    if (first) requestAnimationFrame(flush);
  });

  const end = e => {
    if (!drag || e.pointerId !== drag.pointerId) return;
    const d = drag;
    drag = null;
    svg.classList.remove('panning');
    if (d.mode === 'pan') {
      reportView();
      return;
    }
    if (d.mode === 'box') {
      hideBox();
      if (!d.moved) { dotnet.invokeMethodAsync('OnBackgroundClick'); return; }
      const a = toDiagram(d.sx, d.sy), b = toDiagram(e.clientX, e.clientY);
      dotnet.invokeMethodAsync('OnBoxSelect', Math.min(a.x, b.x), Math.min(a.y, b.y), Math.max(a.x, b.x), Math.max(a.y, b.y), d.add);
      return;
    }
    pending = null;
    const p = toDiagram(e.clientX, e.clientY);
    dotnet.invokeMethodAsync(e.type === 'pointercancel' ? 'OnPointerCancel' : 'OnPointerUp', p.x, p.y, d.moved);
  };
  svg.addEventListener('pointerup', end);
  svg.addEventListener('pointercancel', end);

  // palette drag: a preview follows the pointer (one .NET call per frame); the key is set by the palette's dragstart
  let dragOver = null;
  const dragClear = () => { dragOver = null; dotnet.invokeMethodAsync('OnPaletteDragOver', null, 0, 0); };
  window.homelabDiagram.dragEnded = dragClear;
  svg.addEventListener('dragover', e => {
    e.preventDefault();
    e.dataTransfer.dropEffect = 'copy';
    if (!window.homelabPreset) return;
    const p = toDiagram(e.clientX, e.clientY);
    const first = dragOver === null;
    dragOver = { key: window.homelabPreset, x: p.x, y: p.y };
    if (first) requestAnimationFrame(() => {
      const d = dragOver;
      if (!d) return;
      dragOver = null;
      dotnet.invokeMethodAsync('OnPaletteDragOver', d.key, d.x, d.y);
    });
  });
  svg.addEventListener('dragleave', e => { if (!svg.contains(e.relatedTarget)) dragClear(); });
  svg.addEventListener('drop', e => {
    e.preventDefault();
    dragOver = null;
    const key = e.dataTransfer.getData('text/x-homelab-preset');
    if (!key) return;
    const p = toDiagram(e.clientX, e.clientY);
    dotnet.invokeMethodAsync('OnPaletteDrop', key, p.x, p.y);
  });

  // keyboard focus rings only after Tab, not after mouse clicks
  document.addEventListener('pointerdown', () => document.body.classList.remove('kbd'), true);
  document.addEventListener('keydown', e => {
    if (e.key === 'Tab') document.body.classList.add('kbd');
    // an open dialog owns the keyboard: Esc closes it, Tab stays inside, no editor shortcuts underneath
    const modal = topModal();
    if (modal) {
      if (e.key === 'Escape') { e.preventDefault(); modal.querySelector('[data-close]')?.click(); }
      else if (e.key === 'Tab') trapTab(modal, e);
      return;
    }
    // an editor in an inventory cell: Tab goes on to the next cell (the editor does that), not to the next control on the page
    if (e.key === 'Tab' && e.target.closest?.('.inv-table .inv-editor, .inv-table .combo')) e.preventDefault();
    // a list to type into: the arrows and Enter move and pick in its list, not in its text
    if (e.target.classList?.contains('combo-input') && ['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Enter'].includes(e.key)) e.preventDefault();
    // the outline is a tree: arrows, Home/End, Enter and Space act on it, not on the canvas
    const tree = e.target.closest?.('.outline-tree');
    if (tree && outlineKey(tree, e)) return;
    // the inventory is a grid: arrows, Home/End, Page Up/Down, Enter, F2 and Space act on its cells
    const grid = e.target.closest?.('.inv-table');
    if (grid && gridKey(grid, e)) return;
    // a menu (context menu, the link kinds, Layers): arrows move between its items; Enter and Space press the focused one
    // (the browser does that); no editor shortcuts underneath, only Escape closes it
    const menu = e.target.closest?.('.context-menu');
    if (menu) {
      if (menuKey(menu, e)) return;
      if (e.key !== 'Escape') return;
      // a toolbar dropdown closes on its own (its backdrop), and the selection on the canvas stays
      if (menu.classList.contains('dropdown')) {
        e.preventDefault();
        const opener = menu.parentElement?.querySelector('[aria-haspopup]');
        menu.previousElementSibling?.click();
        opener?.focus({ preventScroll: true });
        return;
      }
    }
    if (e.key === ' ' && !isTyping(e) && !isChoice(e)) { spaceDown = true; svg.classList.add('space'); }
    // Ctrl+S and Ctrl+F also work while typing in a field (Ctrl+Z there is the field's own text undo);
    // a list or a checkbox also passes on undo and redo, and keeps the rest (arrows, Space, Enter, Escape, letters, Delete)
    const ctrl = (e.ctrlKey || e.metaKey) && !e.altKey;
    if (isTyping(e) && !(ctrl && 'sSfF'.includes(e.key))) return;
    if (isChoice(e) && !(ctrl && 'sSfFzZyY'.includes(e.key))) return;
    // Ctrl+V is left to the browser: its paste event (below) brings the clipboard's text along
    if (ctrl && (e.key === 'v' || e.key === 'V')) { pasteKeyAt = performance.now(); return; }
    const handled = dotnet.invokeMethod('OnKey', e.key, e.ctrlKey || e.metaKey, e.shiftKey);
    if (handled) e.preventDefault();
  });
  // Ctrl+V outside a field pastes onto the canvas. The text comes with the event, so the browser doesn't ask for permission
  // (navigator.clipboard.readText() makes Firefox show a "Paste" button every time); a field with text pastes into itself.
  document.addEventListener('paste', e => {
    if (topModal() || isTyping(e) || isChoice(e)) return;
    // only the keyboard's paste: Linux pastes the selected text on a middle click (also used to pan), Edit menus too
    if (performance.now() - pasteKeyAt > 1000) return;
    pasteKeyAt = 0;
    e.preventDefault();
    dotnet.invokeMethodAsync('OnPaste', e.clipboardData?.getData('text/plain') ?? '');
  });
  document.addEventListener('keyup', e => {
    if (e.key === ' ') { spaceDown = false; svg.classList.remove('space'); }
  });

  window.addEventListener('beforeunload', () => dotnet.invokeMethod('OnUnload'));
  watchModals();
  watchChoices();
}

// ---------------------------------------------------------------- dialogs: focus moves in, stays in, and returns

const FOCUSABLE = 'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

function topModal() {
  const all = document.querySelectorAll('.modal-backdrop .modal');
  return all.length ? all[all.length - 1] : null;
}

function focusables(m) { return [...m.querySelectorAll(FOCUSABLE)].filter(el => el.offsetParent !== null); }

function focusFirst(m) {
  const el = m.querySelector('[autofocus]') ?? m.querySelector('.modal-foot .btn.primary:not([disabled])')
    ?? focusables(m.querySelector('.modal-body') ?? m)[0] ?? focusables(m)[0];
  el?.focus({ preventScroll: true });
}

function trapTab(m, e) {
  const els = focusables(m);
  if (!els.length) { e.preventDefault(); return; }
  const first = els[0], last = els[els.length - 1], active = document.activeElement;
  if (!m.contains(active)) { e.preventDefault(); first.focus(); }
  else if (e.shiftKey && active === first) { e.preventDefault(); last.focus(); }
  else if (!e.shiftKey && active === last) { e.preventDefault(); first.focus(); }
}

/** Moves focus into a dialog when it opens and back to what had it (e.g. the button that opened it) when it closes. */
function watchModals() {
  let shown = null, opener = null;
  new MutationObserver(() => {
    const m = topModal();
    if (m === shown) return;
    if (m && !shown) opener = document.activeElement;
    shown = m;
    if (m) {
      if (!m.contains(document.activeElement)) focusFirst(m);
      return;
    }
    const back = opener;
    opener = null;
    if (back?.isConnected && back !== document.body) back.focus({ preventScroll: true });
    else svg.focus({ preventScroll: true });
  }).observe(document.body, { childList: true, subtree: true });
}

// Blazor draws a list's choice as the `selected` attribute of an option. Once the user has picked an option, the browser
// no longer follows that attribute, so after an undo or a redo the list would still show the old choice: follow it here.
function watchChoices() {
  new MutationObserver(records => {
    for (const r of records) {
      const o = r.target;
      if (o.tagName === 'OPTION' && o.hasAttribute('selected') && !o.selected) o.selected = true;
    }
  }).observe(document.body, { attributes: true, attributeFilter: ['selected'], subtree: true });
}

// one move in flight at a time: when .NET is slower than the frame rate, moves are dropped instead of queued
let moving = false;
function flush() {
  if (!pending || moving) return;
  const p = pending;
  pending = null;
  moving = true;
  dotnet.invokeMethodAsync('OnPointerMove', p.x, p.y, p.alt).finally(() => {
    moving = false;
    if (pending) requestAnimationFrame(flush);
  });
}

let hoverTimer = 0;
let lastHover = null;
function hover(p) {
  lastHover = p;
  if (hoverTimer) return;
  hoverTimer = requestAnimationFrame(() => {
    hoverTimer = 0;
    dotnet.invokeMethodAsync('OnHover', lastHover.x, lastHover.y);
  });
}

let boxEl = null;
function drawBox(x0, y0, x1, y1) {
  if (!boxEl) {
    boxEl = document.createElement('div');
    boxEl.className = 'box-select';
    svg.parentElement.appendChild(boxEl);
  }
  const r = svg.getBoundingClientRect();
  Object.assign(boxEl.style, {
    display: 'block', left: `${Math.min(x0, x1) - r.left}px`, top: `${Math.min(y0, y1) - r.top}px`,
    width: `${Math.abs(x1 - x0)}px`, height: `${Math.abs(y1 - y0)}px`,
  });
}
function hideBox() { if (boxEl) boxEl.style.display = 'none'; }

export function getView() { return view; }

/** Diagram point → position inside the canvas element (for overlays such as the rename field). */
export function toLocal(x, y) {
  const r = svg.getBoundingClientRect();
  return { x: view.x + x * view.k, y: view.y + y * view.k, k: view.k, w: visibleWidth(r), h: r.height };
}

/** Width of the canvas that the floating properties panel (narrow windows) leaves visible; it shows while something is selected. */
function visibleWidth(r) {
  const ed = svg.closest('.editor');
  if (!ed?.classList.contains('right-overlay')) return r.width;
  const panel = Math.min(parseFloat(getComputedStyle(ed).getPropertyValue('--right-w')) || 360, window.innerWidth - 56 - 32);
  return Math.max(Math.min(r.width, 240), r.width - panel);
}

/** System clipboard (falls back silently when the browser refuses). Reading is for the menus' Paste only: Ctrl+V gets the
 *  text from the paste event, without the browser's prompt. Plain http on a LAN address (a self-hosted server) is not a
 *  secure context and has no navigator.clipboard: writing goes through the copy command there, which the browser allows
 *  right after a key press or a click; reading has no way there, so the menus' Paste takes the last copy. */
export async function clipWrite(text) {
  if (navigator.clipboard?.writeText) {
    try { await navigator.clipboard.writeText(text); return true; } catch { }
  }
  return copyCommand(text);
}

function copyCommand(text) {
  let done = false;
  const onCopy = e => { e.clipboardData.setData('text/plain', text); e.preventDefault(); done = true; };
  document.addEventListener('copy', onCopy, true);
  try { document.execCommand('copy'); } catch { } finally { document.removeEventListener('copy', onCopy, true); }
  return done;
}
export async function clipRead() {
  try { return await navigator.clipboard.readText(); } catch { return null; }
}
/** False over plain http on a LAN address: no clipboard reading, no file picker there. */
export function secureContext() { return window.isSecureContext !== false; }

// ---------------------------------------------------------------- menus

function menuItems(menu) { return [...menu.querySelectorAll('.menu-item:not([disabled])')]; }

/** Arrow keys, Home and End in an open menu. Returns true when the key was handled here. */
function menuKey(menu, e) {
  const items = menuItems(menu);
  if (!items.length) return false;
  const i = items.indexOf(document.activeElement);
  let next = null;
  switch (e.key) {
    case 'ArrowDown': next = items[(i + 1) % items.length]; break;
    case 'ArrowUp': next = items[(i - 1 + items.length) % items.length]; break;
    case 'Home': next = items[0]; break;
    case 'End': next = items[items.length - 1]; break;
    default: return false;
  }
  e.preventDefault();
  next.focus({ preventScroll: true });
  return true;
}

/** A menu that just opened takes the keyboard: its default item (the link kind the template suggests), else the menu itself. */
export function focusMenu(menu) {
  (menu?.querySelector('.menu-item.default:not([disabled])') ?? menu)?.focus({ preventScroll: true });
}

/** A list whose change was refused shows its actual value again. */
export function setSelect(el, value) { if (el && el.value !== value) el.value = value; }

// preventScroll: the page has overflow hidden, but focus() would still scroll it sideways to an input near the edge
export function focusSelect(el) { try { el.focus({ preventScroll: true }); el.select?.(); } catch { } }

/** Focus (and select the text of) an element by id, e.g. a row that was just added. */
export function focusId(id, select) {
  const el = document.getElementById(id);
  if (!el) return;
  el.focus({ preventScroll: false });
  if (select) el.select?.();
}

// ---------------------------------------------------------------- outline (tree of every node)

function treeRows(tree) { return [...tree.querySelectorAll('[role=treeitem]')]; }

function focusRow(rows, row) {
  if (!row) return;
  for (const r of rows) r.tabIndex = r === row ? 0 : -1;
  row.focus();
  scrollIntoPanel(row.id);
}

/** Keys on a focused outline row. Returns true when the key was handled here. */
function outlineKey(tree, e) {
  const row = e.target.closest?.('[role=treeitem]');
  if (!row) return false;
  const rows = treeRows(tree), i = rows.indexOf(row);
  const level = +row.getAttribute('aria-level');
  const toggle = () => row.querySelector('.ol-twisty')?.click();
  switch (e.key) {
    case 'ArrowDown': focusRow(rows, rows[i + 1]); break;
    case 'ArrowUp':
      if (i === 0) tree.closest('.outline')?.querySelector('.ol-search input')?.focus();
      else focusRow(rows, rows[i - 1]);
      break;
    case 'Home': focusRow(rows, rows[0]); break;
    case 'End': focusRow(rows, rows[rows.length - 1]); break;
    case 'ArrowRight':
      if (row.getAttribute('aria-expanded') === 'false') toggle();
      else if (row.getAttribute('aria-expanded') === 'true') focusRow(rows, rows[i + 1]);
      break;
    case 'ArrowLeft':
      if (row.getAttribute('aria-expanded') === 'true') toggle();
      else focusRow(rows, rows.slice(0, i).reverse().find(r => +r.getAttribute('aria-level') < level));
      break;
    case 'Enter': case ' ': row.click(); break;
    default: return false;
  }
  e.preventDefault();
  return true;
}

/** From the search box, ArrowDown goes into the tree. */
export function focusFirstRow(outline) {
  const rows = treeRows(outline);
  focusRow(rows, rows.find(r => r.getAttribute('aria-selected') === 'true') ?? rows[0]);
}

/**
 * Drag rows of nested nodes (zones, groups, chips) before / after a sibling or into a container. Each row carries what
 * it may hold (data-accepts), what its parent may hold (data-parent-accepts) and its ancestors (data-anc), all from
 * Core's nesting rules, so only drops the move command will take are offered. The drop calls OnOutlineDrop.
 */
export function initOutline(el, dotnetRef) {
  let drag = null;   // {id, kind}
  let marked = null;
  const clear = () => { marked?.classList.remove('drop-before', 'drop-after', 'drop-into'); marked = null; };
  const where = (row, e) => {
    if (!drag || row.dataset.id === drag.id || (row.dataset.anc ?? '').split(' ').includes(drag.id)) return null;
    const into = (row.dataset.accepts ?? '').split(' ').includes(drag.kind);
    const beside = (row.dataset.parentAccepts ?? '').split(' ').includes(drag.kind);
    const b = row.getBoundingClientRect(), f = (e.clientY - b.top) / b.height;
    if (into && (!beside || (f > 0.25 && f < 0.75))) return 'into';
    if (beside) return f < 0.5 ? 'before' : 'after';
    return null;
  };
  el.addEventListener('dragstart', e => {
    const row = e.target.closest?.('[role=treeitem][draggable=true]');
    if (!row) return;
    drag = { id: row.dataset.id, kind: row.dataset.kind };
    e.dataTransfer.setData('text/x-homelab-node', drag.id);
    e.dataTransfer.effectAllowed = 'move';
    row.classList.add('dragging');
  });
  el.addEventListener('dragover', e => {
    const row = e.target.closest?.('[role=treeitem]');
    const pos = row ? where(row, e) : null;
    if (marked !== row || !marked?.classList.contains('drop-' + pos)) {
      clear();
      if (pos) { row.classList.add('drop-' + pos); marked = row; }
    }
    if (!pos) return;
    e.preventDefault();
    e.dataTransfer.dropEffect = 'move';
  });
  el.addEventListener('dragleave', e => { if (!el.contains(e.relatedTarget)) clear(); });
  el.addEventListener('drop', e => {
    const row = e.target.closest?.('[role=treeitem]');
    const pos = row ? where(row, e) : null;
    const id = drag?.id;
    clear();
    if (!pos || !id) return;
    e.preventDefault();
    dotnetRef.invokeMethodAsync('OnOutlineDrop', id, row.dataset.id, pos);
  });
  el.addEventListener('dragend', () => {
    clear();
    el.querySelector('.dragging')?.classList.remove('dragging');
    drag = null;
  });
}

// ---------------------------------------------------------------- inventory (a grid: one row per device and item)

// {root (the scroll area), dotnet, active: {id, col}, pressed: the cell that had the keyboard when the pointer went down}
let inv = null;
let invRowTimer = 0;

function invTable() { return inv?.root.querySelector('.inv-table') ?? null; }
function invRows() { const t = invTable(); return t ? [...t.querySelectorAll('tbody tr[data-id]')] : []; }
function invCells(tr) { return tr ? [...tr.querySelectorAll('td[data-col]')] : []; }
function invEditing() { return invTable()?.dataset.mode === 'edit'; }

/** Makes a row (reading) or a cell (editing) the grid's one tab stop. */
function invStop(el) {
  const t = invTable();
  if (!t || !el) return;
  for (const c of t.querySelectorAll('tbody [tabindex="0"]')) if (c !== el) c.tabIndex = -1;
  el.tabIndex = 0;
}

/** Moves the keyboard to a row or a cell. */
function invFocus(el, scroll = true) {
  if (!el || !inv) return;
  invStop(el);
  el.focus({ preventScroll: true });
  if (scroll) el.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  const tr = el.closest('tr[data-id]');
  inv.active = { id: tr?.dataset.id ?? null, col: el.dataset.col ?? inv.active?.col ?? null };
}

/** The keyboard moved to another row: select it once the keys rest (a held arrow key doesn't redraw for every row it passes). */
function invRowMoved(id) {
  clearTimeout(invRowTimer);
  invRowTimer = setTimeout(() => inv?.dotnet.invokeMethodAsync('OnRowFocus', id), 60);
}

/** Keys on a focused row or cell of the inventory. Returns true when the key was handled here (the rest go to the editor's shortcuts). */
function gridKey(table, e) {
  if (!inv) return false;
  return table.dataset.mode === 'edit' ? gridKeyEdit(table, e) : gridKeyView(e);
}

/** Reading: the rows are the stops. Arrows, Home/End and Page Up/Down move (the details follow), Enter opens the details. */
function gridKeyView(e) {
  const tr = e.target.closest?.('tbody tr[data-id]');
  if (!tr || e.target !== tr || e.ctrlKey || e.metaKey || e.altKey) return false;
  const rows = invRows(), r = rows.indexOf(tr);
  let next = null;
  switch (e.key) {
    case 'ArrowDown': next = rows[Math.min(rows.length - 1, r + 1)]; break;
    case 'ArrowUp':
      if (r === 0) { e.preventDefault(); document.getElementById('inv-filter')?.focus(); return true; }
      next = rows[r - 1];
      break;
    case 'Home': next = rows[0]; break;
    case 'End': next = rows[rows.length - 1]; break;
    case 'PageDown': next = rows[Math.min(rows.length - 1, r + 10)]; break;
    case 'PageUp': next = rows[Math.max(0, r - 10)]; break;
    case 'Enter':
      if (!e.repeat) inv.dotnet.invokeMethodAsync('OnRowOpen', tr.dataset.id);
      e.preventDefault();
      return true;
    default: return false;
  }
  e.preventDefault();
  if (next && next !== tr) {
    invFocus(next);
    invRowMoved(next.dataset.id);
  }
  return true;
}

/** Editing: the cells are the stops. Arrows move, Tab goes to the next cell that can be changed (then to the add row), Enter or
 *  F2 edits, typing starts an edit with that character, Space ticks the row. */
function gridKeyEdit(table, e) {
  const td = e.target.closest?.('td[data-col]');
  if (!td || e.target !== td || e.altKey) return false;
  const tr = td.parentElement, rows = invRows(), r = rows.indexOf(tr);
  const cells = invCells(tr), c = cells.indexOf(td);
  const at = (row, col) => invCells(rows[Math.max(0, Math.min(rows.length - 1, row))])[col] ?? null;
  const ctrl = e.ctrlKey || e.metaKey;
  let next = null;
  switch (e.key) {
    case 'ArrowDown': next = at(r + 1, c); break;
    case 'ArrowUp': next = at(r - 1, c); break;
    case 'ArrowRight': next = cells[c + 1] ?? null; break;
    case 'ArrowLeft': next = cells[c - 1] ?? null; break;
    case 'Home': next = ctrl ? at(0, c) : cells[0]; break;
    case 'End': next = ctrl ? at(rows.length - 1, c) : cells[cells.length - 1]; break;
    case 'PageDown': next = at(r + 10, c); break;
    case 'PageUp': next = at(r - 10, c); break;
    case 'Tab': {
      if (ctrl) return false;
      next = invNextEditable(table, td, e.shiftKey);
      if (next) break;
      const add = !e.shiftKey && document.getElementById('inv-add-name');
      if (!add) return false;   // the browser moves on
      e.preventDefault();
      add.focus();
      return true;
    }
    case 'Enter': case 'F2':
      // only a fresh press on the cell itself: the Enter that ends an edit (in the editor) or a held key never opens the next one
      if (!e.repeat && !ctrl) inv.dotnet.invokeMethodAsync('OnCellKey', tr.dataset.id, td.dataset.col, e.key);
      e.preventDefault();
      return true;
    case ' ':
      inv.dotnet.invokeMethodAsync('OnRowToggle', tr.dataset.id, e.shiftKey);
      e.preventDefault();
      return true;
    default:
      // a character typed on a cell that can be changed starts an edit with it, as in a spreadsheet
      if (e.key.length === 1 && !ctrl && td.hasAttribute('data-edit') && !e.repeat) {
        inv.dotnet.invokeMethodAsync('OnCellKey', tr.dataset.id, td.dataset.col, e.key);
        e.preventDefault();
        return true;
      }
      return false;
  }
  e.preventDefault();
  if (next && next !== td) {
    const moved = next.parentElement !== tr;
    invFocus(next);
    // Shift+Up/Down ticks the rows passed over, like Shift+click; a plain move makes the row the current one
    if (moved && e.shiftKey && (e.key === 'ArrowDown' || e.key === 'ArrowUp')) inv.dotnet.invokeMethodAsync('OnRowExtend', tr.dataset.id, next.parentElement.dataset.id);
    else if (moved) invRowMoved(next.parentElement.dataset.id);
  }
  return true;
}

/** The next (or previous) cell that can be changed, in reading order; null at the end. */
function invNextEditable(table, td, back) {
  const all = [...table.querySelectorAll('tbody td[data-edit]')];
  const i = all.indexOf(td);
  if (i >= 0) return all[back ? i - 1 : i + 1] ?? null;
  const after = all.filter(c => td.compareDocumentPosition(c) & Node.DOCUMENT_POSITION_FOLLOWING);
  return back ? all.filter(c => !after.includes(c)).pop() ?? null : after[0] ?? null;
}

/** Clicks on rows (the details, or the row to edit), checkboxes (tick), the Show button, and double-clicks (open a row's
 *  details while reading, edit a cell while editing). */
export function initInventory(root, dotnetRef) {
  // called after every drawing: only an element it hasn't seen yet gets the listeners
  if (inv?.root === root) return;
  inv = { root, dotnet: dotnetRef, active: inv?.active ?? null, pressed: null };
  root.addEventListener('mousedown', e => {
    const td = e.target.closest('tbody td[data-col]');
    // a second click on the cell that has the keyboard edits it
    inv.pressed = td && document.activeElement === td ? td : null;
    // Shift-, Ctrl- and double-clicks tick rows or open an editor, not select the text in the cells (an open editor's text can be)
    if (!(e.shiftKey || e.ctrlKey || e.metaKey || e.detail > 1)) return;
    if (e.target.closest('tbody tr[data-id]') && !e.target.closest('.inv-editor, .combo')) e.preventDefault();
  });
  root.addEventListener('click', e => {
    const tr = e.target.closest('tbody tr[data-id]');
    if (!tr || e.target.closest('.inv-editor, .combo')) return;   // the open editor in a cell
    const td = e.target.closest('td[data-col]');
    const id = tr.dataset.id, ctrl = e.ctrlKey || e.metaKey;
    if (e.target.closest('.inv-check') || (td?.dataset.col === '_check' && invEditing())) {
      e.preventDefault();   // the ticks set the box
      invFocus(td, false);
      dotnetRef.invokeMethodAsync('OnRowToggle', id, e.shiftKey);
      return;
    }
    if (e.target.closest('.inv-show')) {
      dotnetRef.invokeMethodAsync('OnShowRow', id);
      return;
    }
    if (!invEditing()) {
      invFocus(tr, false);
      dotnetRef.invokeMethodAsync('OnRowClick', id, ctrl, e.shiftKey);
      return;
    }
    if (td) invFocus(td, false);
    if (td && inv.pressed === td && !ctrl && !e.shiftKey && td.hasAttribute('data-edit')) {
      dotnetRef.invokeMethodAsync('OnCellKey', id, td.dataset.col, 'click');
      return;
    }
    dotnetRef.invokeMethodAsync('OnRowClick', id, ctrl, e.shiftKey);
  });
  root.addEventListener('dblclick', e => {
    if (e.target.closest('.inv-editor, .combo, .inv-check, .inv-show')) return;
    // reading: the row's details, the properties panel shown also when it was hidden (a click leaves a hidden panel alone)
    const tr = e.target.closest('tbody tr[data-id]');
    if (tr && !invEditing()) {
      dotnetRef.invokeMethodAsync('OnRowOpen', tr.dataset.id);
      return;
    }
    const td = e.target.closest('tbody td[data-col]');
    if (!td || !invEditing()) return;
    dotnetRef.invokeMethodAsync('OnCellKey', td.parentElement.dataset.id, td.dataset.col, 'dblclick');
  });
}

/** After the table was drawn: exactly one row (reading) or cell (editing) is the tab stop: the last active one, else the first. */
export function inventoryRendered() {
  const t = invTable();
  if (!t) return;
  const tr = inv.active?.id ? invRows().find(x => x.dataset.id === inv.active.id) : null;
  const stop = t.dataset.mode === 'edit'
    ? tr?.querySelector(`td[data-col="${CSS.escape(inv.active.col ?? 'name')}"]`) ?? tr?.querySelector('td[data-col="name"]') ?? t.querySelector('tbody td[data-col="name"]')
    : tr ?? t.querySelector('tbody tr[data-id]');
  invStop(stop);
}

/** The keyboard on a row (reading) or one of its cells (editing; the name without a column), e.g. back after an edit. */
export function inventoryFocus(id, col) {
  if (!inv) return;
  const tr = invRows().find(t => t.dataset.id === id);
  if (!tr) return;
  const el = invEditing() ? tr.querySelector(`td[data-col="${CSS.escape(col ?? 'name')}"]`) ?? tr.querySelector('td[data-col="name"]') : tr;
  invFocus(el);
}

/** A row picked elsewhere (the details pane, a problem, the canvas): scrolled into view and made the tab stop, without the keyboard. */
export function inventoryReveal(id) {
  if (!inv) return;
  const tr = invRows().find(t => t.dataset.id === id);
  if (!tr) return;
  tr.scrollIntoView({ block: 'nearest' });
  const el = invEditing() ? tr.querySelector(`td[data-col="${CSS.escape(inv.active?.col ?? 'name')}"]`) ?? tr.querySelector('td[data-col="name"]') : tr;
  invStop(el);
  inv.active = { id, col: el?.dataset.col ?? inv.active?.col ?? null };
}


export function disposeInventory() { inv = null; }

/** Focus a cell editor: its text selected (typing replaces it), or the caret at the end (an edit started by typing). */
export function focusEditor(id, selectAll) {
  const el = document.getElementById(id);
  if (!el) return;
  el.focus({ preventScroll: true });
  if (selectAll) el.select?.();
  else { const n = el.value?.length ?? 0; el.setSelectionRange?.(n, n); }
}

/** An open list under a combobox: upwards when there is no room below, and its highlighted option in view. */
export function comboShow(list) {
  if (!list?.isConnected) return;
  const anchor = list.parentElement.getBoundingClientRect();
  const box = list.closest('.inv-scroll')?.getBoundingClientRect() ?? { top: 0, bottom: window.innerHeight - 40 };
  if (!list.classList.contains('up') && anchor.bottom + list.offsetHeight > box.bottom && anchor.top - box.top > box.bottom - anchor.bottom)
    list.classList.add('up');
  const a = list.querySelector('.active');
  if (!a) return;
  if (a.offsetTop < list.scrollTop) list.scrollTop = a.offsetTop;
  else if (a.offsetTop + a.offsetHeight > list.scrollTop + list.clientHeight) list.scrollTop = a.offsetTop + a.offsetHeight - list.clientHeight;
}

/** Shown columns and sort of the inventory (this browser only). */
const INVENTORY_KEY = channel() === 'next' ? 'homelab-diagram-next.inventory' : 'inventory';

export function loadInventoryPrefs() {
  try { return JSON.parse(localStorage.getItem(INVENTORY_KEY) ?? 'null'); } catch { return null; }
}

export function saveInventoryPrefs(prefs) {
  try { localStorage.setItem(INVENTORY_KEY, JSON.stringify(prefs)); } catch { }
}

/** Focus the first control of a form (Edit selected… in the panel). */
export function focusFirstIn(selector) {
  const root = document.querySelector(selector);
  const el = root?.querySelector('select:not([disabled]), input:not([disabled]), button:not([disabled])');
  root?.scrollIntoView({ block: 'nearest' });
  el?.focus({ preventScroll: true });
}

export function setZoom(k) {
  const r = svg.getBoundingClientRect();
  const mx = r.width / 2, my = r.height / 2;
  k = Math.min(4, Math.max(0.1, k));
  view.x = mx - (mx - view.x) * (k / view.k);
  view.y = my - (my - view.y) * (k / view.k);
  view.k = k;
  apply();
  reportView();
}

/** Fit a diagram rectangle into the visible canvas (never above 100 %); topLeft = start at the top-left corner instead of centring. */
export function fit(x, y, w, h, topLeft) {
  const r = svg.getBoundingClientRect();
  if (!r.width || !w || !h) return;
  const pad = 48;
  const k = Math.min(1, Math.max(0.1, Math.min((r.width - pad * 2) / w, (r.height - pad * 2) / h)));
  view = topLeft ? { k, x: pad - x * k, y: pad - y * k } : { k, x: (r.width - w * k) / 2 - x * k, y: (r.height - h * k) / 2 - y * k };
  apply();
  reportView();
}

/** Whether a diagram rectangle is fully in view; null while the canvas is hidden (the inventory is shown). */
export function inView(x, y, w, h) {
  const r = svg.getBoundingClientRect();
  if (!r.width) return null;
  const sx = view.x + x * view.k, sy = view.y + y * view.k;
  return sx >= 0 && sy >= 0 && sx + w * view.k <= visibleWidth(r) && sy + h * view.k <= r.height;
}

/** Pan just enough that a diagram rectangle is fully visible; zoom out only when it can't fit. */
export function reveal(x, y, w, h) {
  const r = svg.getBoundingClientRect();
  if (!r.width) return;
  const pad = 32, vw = visibleWidth(r);
  if (w * view.k > vw - pad * 2 || h * view.k > r.height - pad * 2) {
    const k = Math.max(0.1, Math.min((vw - pad * 2) / w, (r.height - pad * 2) / h));
    view = { k, x: (vw - w * k) / 2 - x * k, y: (r.height - h * k) / 2 - y * k };
  } else {
    const sx = view.x + x * view.k, sy = view.y + y * view.k, sr = sx + w * view.k, sb = sy + h * view.k;
    const dx = sx < pad ? pad - sx : sr > vw - pad ? vw - pad - sr : 0;
    const dy = sy < pad ? pad - sy : sb > r.height - pad ? r.height - pad - sb : 0;
    if (!dx && !dy) return;
    view.x += dx;
    view.y += dy;
  }
  apply();
  reportView();
}

/** Centre a diagram rectangle in the view (a short glide). Zooms out when it doesn't fit, and in to a readable size
 *  when the view is zoomed far out (finding something from the outline should show it, not a speck). */
export function focusRect(x, y, w, h) {
  const r = svg.getBoundingClientRect();
  if (!r.width || !w || !h) return;
  const pad = 48, vw = visibleWidth(r);
  const fitK = Math.max(0.1, Math.min((vw - pad * 2) / w, (r.height - pad * 2) / h));
  let k = view.k;
  if (k > fitK) k = fitK;
  else if (k < 0.6) k = Math.min(fitK, 0.8);
  const to = { k, x: vw / 2 - (x + w / 2) * k, y: r.height / 2 - (y + h / 2) * k };
  const from = { ...view };
  const reduce = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches;
  if (reduce) { view = to; apply(); reportView(); return; }
  const t0 = performance.now(), ms = 220;
  const step = now => {
    const t = Math.min(1, (now - t0) / ms), e = 1 - Math.pow(1 - t, 3);
    view = { k: from.k + (to.k - from.k) * e, x: from.x + (to.x - from.x) * e, y: from.y + (to.y - from.y) * e };
    apply();
    if (t < 1) requestAnimationFrame(step); else reportView();
  };
  requestAnimationFrame(step);
}

/** Diagram coordinates of the visible centre (where click-to-add places nodes). */
export function center() {
  const r = svg.getBoundingClientRect();
  return toDiagram(r.left + visibleWidth(r) / 2, r.top + r.height / 2);
}

// ---------------------------------------------------------------- files

export async function saveText(suggestedName, text, mime) {
  const blob = new Blob([text], { type: mime });
  if (window.showSaveFilePicker) {
    try {
      const handle = await window.showSaveFilePicker({ suggestedName, types: [{ description: 'Homelab diagram', accept: { [mime]: ['.' + suggestedName.split('.').pop()] } }] });
      const w = await handle.createWritable();
      await w.write(blob);
      await w.close();
      return handle.name;
    } catch (err) {
      if (err.name === 'AbortError') return null;
    }
  }
  download(blob, suggestedName);
  return suggestedName;
}

function download(blob, name) {
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = name;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(a.href), 10000);
}

export function openText(accept) {
  return new Promise(resolve => {
    const input = document.createElement('input');
    input.type = 'file';
    input.accept = accept;
    input.onchange = async () => {
      const f = input.files?.[0];
      resolve(f ? { name: f.name, text: await f.text() } : null);
    };
    input.oncancel = () => resolve(null);
    input.click();
  });
}

/** Let the user pick an image for an icon. Resolves to { name, svg } (the file name, the icon as SVG text),
 *  { error: 'not-image' | 'too-big' }, or null when cancelled.
 *  - SVG: parsed and cleaned (no scripts, event handlers, foreign content or javascript: links; icons are only ever
 *    drawn as images, so this is a second line of defence) and given a viewBox so it scales into the icon's box.
 *  - PNG, JPG, WebP, GIF, ICO, and an SVG too big for a project file: drawn onto a square of at most 256 px (padded,
 *    never stretched) and wrapped in an SVG, because a project stores its icons as SVG. */
export function pickIconFile() {
  return new Promise(resolve => {
    const input = document.createElement('input');
    input.type = 'file';
    input.accept = '.svg,.png,.jpg,.jpeg,.webp,.gif,.ico,image/svg+xml,image/png,image/jpeg,image/webp,image/gif,image/x-icon';
    input.onchange = async () => {
      const f = input.files?.[0];
      if (!f) return resolve(null);
      if (f.size > 5 * 1024 * 1024) return resolve({ error: 'too-big' });
      try {
        const isSvg = f.type === 'image/svg+xml' || /\.svg$/i.test(f.name);
        let svg = isSvg ? cleanSvg(await f.text()) : null;
        if (isSvg && svg === null) return resolve({ error: 'not-image' });
        if (svg === null || svg.length > 400 * 1024) svg = await rasterIcon(f);
        resolve(svg === null ? { error: 'not-image' } : { name: f.name, svg });
      } catch {
        resolve({ error: 'not-image' });
      }
    };
    input.oncancel = () => resolve(null);
    input.click();
  });
}

/** The SVG text cleaned for use as an icon, or null when it isn't an SVG. */
function cleanSvg(text) {
  const doc = new DOMParser().parseFromString(text, 'image/svg+xml');
  const root = doc.documentElement;
  if (doc.querySelector('parsererror') || root.localName !== 'svg') return null;
  for (const el of [...root.querySelectorAll('script, foreignObject')]) el.remove();
  for (const el of [root, ...root.querySelectorAll('*')]) {
    for (const a of [...el.attributes]) {
      const isLink = a.localName === 'href' && /^\s*javascript:/i.test(a.value);
      if (/^on/i.test(a.name) || isLink) el.removeAttribute(a.name);
    }
  }
  if (!root.hasAttribute('viewBox')) {
    const w = parseFloat(root.getAttribute('width')), h = parseFloat(root.getAttribute('height'));
    if (w > 0 && h > 0) root.setAttribute('viewBox', `0 0 ${w} ${h}`);
  }
  // the icon's box sets the size: a fixed width and height would draw it at that size, clipped
  if (root.hasAttribute('viewBox')) { root.removeAttribute('width'); root.removeAttribute('height'); }
  return new XMLSerializer().serializeToString(root);
}

/** A raster image (or an SVG file) drawn centred onto a square PNG of at most 256 px, wrapped in an SVG; null when the
 *  browser can't decode it. */
async function rasterIcon(file) {
  const url = URL.createObjectURL(file);
  try {
    const img = new Image();
    const loaded = await new Promise(ok => { img.onload = () => ok(true); img.onerror = () => ok(false); img.src = url; });
    const w = img.naturalWidth || 256, h = img.naturalHeight || 256;
    if (!loaded) return null;
    const side = Math.min(256, Math.max(w, h));
    const k = side / Math.max(w, h);
    const canvas = document.createElement('canvas');
    canvas.width = canvas.height = side;
    canvas.getContext('2d').drawImage(img, (side - w * k) / 2, (side - h * k) / 2, w * k, h * k);
    const png = canvas.toDataURL('image/png');
    return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${side} ${side}">` +
      `<image width="${side}" height="${side}" href="${png}"/></svg>`;
  } finally {
    URL.revokeObjectURL(url);
  }
}

/** Draw an SVG string on a canvas of its size (width, height: the SVG's own, or null to read them from the image) times the
 *  scale scaleFor(width, height) gives, at most 16384 px a side. */
async function drawSvg(svgText, width, height, scaleFor) {
  const url = URL.createObjectURL(new Blob([svgText], { type: 'image/svg+xml' }));
  try {
    const img = new Image();
    img.decoding = 'sync';
    await new Promise((ok, fail) => { img.onload = ok; img.onerror = () => fail(new Error('could not load the SVG')); img.src = url; });
    const w = width ?? img.naturalWidth, h = height ?? img.naturalHeight;
    const max = 16384;
    const s = Math.min(scaleFor(w, h), max / w, max / h);
    const canvas = document.createElement('canvas');
    canvas.width = Math.max(1, Math.round(w * s));
    canvas.height = Math.max(1, Math.round(h * s));
    canvas.getContext('2d').drawImage(img, 0, 0, canvas.width, canvas.height);
    return canvas;
  } finally {
    URL.revokeObjectURL(url);
  }
}

/** Render an SVG string to PNG at the given scale and download it. */
export async function savePng(svgText, width, height, scale, name) {
  const canvas = await drawSvg(svgText, width, height, () => scale);
  const blob = await new Promise(ok => canvas.toBlob(ok, 'image/png'));
  download(blob, name);
  return `${canvas.width}×${canvas.height}`;
}

/** An SVG string as a PNG for an AI assistant (the render tool): its longer side maxPx at most, a small drawing up to twice
 *  its size. { data: base64, width, height }. */
export async function svgToPng(svgText, maxPx) {
  const canvas = await drawSvg(svgText, null, null, (w, h) => Math.min(2, maxPx / Math.max(w, h)));
  const blob = await new Promise(ok => canvas.toBlob(ok, 'image/png'));
  const data = await new Promise((ok, fail) => {
    const r = new FileReader();
    r.onload = () => ok(String(r.result).slice(String(r.result).indexOf(',') + 1));
    r.onerror = () => fail(r.error);
    r.readAsDataURL(blob);
  });
  return { data, width: canvas.width, height: canvas.height };
}

export async function fontsReady() {
  await document.fonts.ready;
}

// ---------------------------------------------------------------- storage channel, IndexedDB (autosave)

/** "next" in the preview of main (next/ on GitHub Pages), else "release"; scripts/build-pages.sh sets it in index.html.
 *  The preview shares its origin with the release, so it keeps its autosave and settings under its own names
 *  (the release keeps the names it always had) and only ever reads the release's autosave. */
function channel() {
  return document.querySelector('meta[name="hd-channel"]')?.content === 'next' ? 'next' : 'release';
}

export function buildChannel() { return channel(); }

const RELEASE_DB = 'homelab-diagram';
const DB_NAME = channel() === 'next' ? 'homelab-diagram-next' : RELEASE_DB;

function db() {
  return new Promise((ok, fail) => {
    const req = indexedDB.open(DB_NAME, 1);
    req.onupgradeneeded = () => req.result.createObjectStore('kv');
    req.onsuccess = () => ok(req.result);
    req.onerror = () => fail(req.error);
  });
}

export async function idbGet(key) {
  const d = await db();
  return new Promise((ok, fail) => {
    const r = d.transaction('kv').objectStore('kv').get(key);
    r.onsuccess = () => ok(r.result ?? null);
    r.onerror = () => fail(r.error);
  });
}

export async function idbSet(key, value) {
  const d = await db();
  return new Promise((ok, fail) => {
    const tx = d.transaction('kv', 'readwrite');
    tx.objectStore('kv').put(value, key);
    tx.oncomplete = () => ok(true);
    tx.onerror = () => fail(tx.error);
  });
}

/** The preview only: a value from the release's database (its autosave, to open a copy). Read-only: a database
 *  that does not exist is not created, and the connection is closed again. Null when there is nothing. */
export async function idbGetRelease(key) {
  if (DB_NAME === RELEASE_DB) return null;
  const d = await new Promise(ok => {
    const req = indexedDB.open(RELEASE_DB);
    req.onupgradeneeded = () => req.transaction.abort();   // it did not exist: aborting leaves no database behind
    req.onsuccess = () => ok(req.result);
    req.onerror = () => ok(null);
  });
  if (!d) return null;
  try {
    if (!d.objectStoreNames.contains('kv')) return null;
    return await new Promise(ok => {
      const r = d.transaction('kv', 'readonly').objectStore('kv').get(key);
      r.onsuccess = () => ok(r.result ?? null);
      r.onerror = () => ok(null);
    });
  } finally {
    d.close();
  }
}

// ---------------------------------------------------------------- local server lifetime

/** Keep a WebSocket open to the local server; it exits ~10 s after the last tab closes.
 *  On static hosting (GitHub Pages) there is no server: nothing to connect, nothing to report. */
export async function connectLifetime(dotnetRef) {
  try {
    const r = await fetch('api/config', { cache: 'no-store' });
    const cfg = r.ok && (r.headers.get('content-type') ?? '').includes('json') ? await r.json() : null;
    if (cfg?.mode !== 'local') return;
  } catch { return; }
  let delay = 1000;
  const open = () => {
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    let ws;
    try { ws = new WebSocket(`${proto}//${location.host}/ws/lifetime`); } catch { return; }
    ws.onopen = () => { delay = 1000; dotnetRef.invokeMethodAsync('OnServerStatus', true); };
    ws.onclose = () => {
      dotnetRef.invokeMethodAsync('OnServerStatus', false);
      setTimeout(open, delay);
      delay = Math.min(delay * 2, 15000);
    };
  };
  open();
}

// ---------------------------------------------------------------- MCP: an AI assistant works on this tab's diagram

let mcp = null;   // { ref, ws, delay, timer, paused, open }

/** Hosted mode: the server's MCP token as the user entered it in the Connect dialog; one per origin, as localStorage is. */
const MCP_TOKEN_KEY = 'homelab-diagram.mcpToken';

function storedMcpToken() {
  try { return localStorage.getItem(MCP_TOKEN_KEY); } catch { return null; }
}

function tabState() { return [document.hasFocus(), document.visibilityState === 'visible']; }

/** Connect to the server's MCP socket when /api/config says MCP is on (local mode, or hosted with a token): tool calls
 *  come in as OnMcpMessage, focus and visibility go out as OnMcpFocus, so the server knows which tab to ask. Reconnects
 *  with backoff like connectLifetime. A hosted server wants its token in the hello: without a stored one the socket waits
 *  for mcpUseToken. { mode, url, token } (url: where assistants connect), or null when MCP is off. */
export async function connectMcp(dotnetRef) {
  let cfg;
  try {
    const r = await fetch('api/config', { cache: 'no-store' });
    cfg = r.ok && (r.headers.get('content-type') ?? '').includes('json') ? await r.json() : null;
  } catch { return null; }
  if (cfg?.mcp !== true) return null;
  const hosted = cfg.mode === 'hosted';
  const info = { mode: cfg.mode, url: new URL('mcp', document.baseURI).href, token: hosted ? storedMcpToken() : null };
  if (mcp) return info;
  mcp = { ref: dotnetRef, ws: null, delay: 1000, timer: 0, paused: hosted && !info.token, open: null };
  const report = () => mcp.ref.invokeMethodAsync('OnMcpFocus', ...tabState());
  window.addEventListener('focus', report);
  window.addEventListener('blur', report);
  document.addEventListener('visibilitychange', report);
  const open = () => {
    mcp.timer = 0;
    if (mcp.paused || mcp.ws) return;
    let ws;
    try { ws = new WebSocket(new URL('ws/mcp', document.baseURI).href.replace(/^http/, 'ws')); } catch { return; }
    mcp.ws = ws;
    ws.onopen = () => { mcp.delay = 1000; mcp.ref.invokeMethodAsync('OnMcpOpen', ...tabState()); };
    ws.onmessage = e => { if (typeof e.data === 'string') mcp.ref.invokeMethodAsync('OnMcpMessage', e.data); };
    ws.onclose = () => {
      if (mcp.ws !== ws) return;   // replaced by a socket with a new token: that one reports
      mcp.ws = null;
      mcp.ref.invokeMethodAsync('OnMcpClosed');
      if (mcp.paused) return;
      mcp.timer = setTimeout(open, mcp.delay);
      mcp.delay = Math.min(mcp.delay * 2, 15000);
    };
  };
  mcp.open = open;
  open();
  return info;
}

/** Hosted mode: keep the server's MCP token in this browser and connect again with it (the hello carries it). */
export function mcpUseToken(token) {
  if (!mcp) return false;
  try { localStorage.setItem(MCP_TOKEN_KEY, token); } catch { /* storage blocked: it lasts for this page */ }
  clearTimeout(mcp.timer);
  mcp.paused = false;
  mcp.delay = 1000;
  const old = mcp.ws;
  mcp.ws = null;
  old?.close();
  mcp.open();
  return true;
}

/** Hosted mode: the server refused the token: forget it and stop reconnecting until the user enters another. */
export function mcpRefused() {
  if (!mcp) return;
  mcp.paused = true;
  clearTimeout(mcp.timer);
  try { localStorage.removeItem(MCP_TOKEN_KEY); } catch { /* nothing stored */ }
}

/** Send one wire message; false when the socket isn't open (the server sends a call again after the reconnect). */
export function mcpSend(text) {
  if (mcp?.ws?.readyState !== WebSocket.OPEN) return false;
  mcp.ws.send(text);
  return true;
}

// ---------------------------------------------------------------- side panels (resize + collapse, remembered)

const PANEL_KEY = channel() === 'next' ? 'homelab-diagram-next.panels' : 'homelab-diagram.panels';
const LIMITS = { left: [180, 420, 232], right: [280, 680, 360] };

function readPanels() {
  try { return JSON.parse(localStorage.getItem(PANEL_KEY)) ?? {}; } catch { return {}; }
}

function writePanels(patch) {
  localStorage.setItem(PANEL_KEY, JSON.stringify({ ...readPanels(), ...patch }));
}

/** Remember the user's own pick: patch = { leftCollapsed } (roomy window), { leftCollapsedTight } (tight window) or { rightCollapsed }. */
export function savePanelState(patch) {
  writePanels(patch);
}

/** The left sidebar's tab ("add" or "outline"). */
export function saveLeftTab(leftTab) {
  writePanels({ leftTab });
}

function room(state) {
  return { width: window.innerWidth, left: state.left ?? LIMITS.left[2], right: state.right ?? LIMITS.right[2] };
}

/** Restore panel widths, wire the resize handles; returns the stored picks and the room for .NET,
 *  and reports the room again whenever the window is resized (once per frame), so the editor can fold its panels. */
export function initPanels(root, dotnetRef) {
  const state = readPanels();
  for (const side of ['left', 'right']) {
    if (state[side]) root.style.setProperty(`--${side}-w`, `${state[side]}px`);
  }
  const clamp = (side, w) => Math.round(Math.min(LIMITS[side][1], Math.max(LIMITS[side][0], w)));
  const set = (side, w) => {
    w = clamp(side, w);
    root.style.setProperty(`--${side}-w`, `${w}px`);
    writePanels({ [side]: w });
  };
  root.addEventListener('pointerdown', e => {
    const handle = e.target.closest?.('[data-resize]');
    if (!handle || e.button !== 0) return;
    e.preventDefault();
    const side = handle.dataset.resize;
    const panel = handle.parentElement;
    const startX = e.clientX, startW = panel.getBoundingClientRect().width;
    handle.setPointerCapture(e.pointerId);
    handle.classList.add('dragging');
    document.body.classList.add('resizing');
    const move = ev => set(side, side === 'left' ? startW + ev.clientX - startX : startW - (ev.clientX - startX));
    const up = () => {
      handle.classList.remove('dragging');
      document.body.classList.remove('resizing');
      handle.removeEventListener('pointermove', move);
      handle.removeEventListener('pointerup', up);
      handle.removeEventListener('pointercancel', up);
    };
    handle.addEventListener('pointermove', move);
    handle.addEventListener('pointerup', up);
    handle.addEventListener('pointercancel', up);
  });
  // double-click resets, arrow keys resize (keyboard users)
  root.addEventListener('dblclick', e => {
    const handle = e.target.closest?.('[data-resize]');
    if (handle) set(handle.dataset.resize, LIMITS[handle.dataset.resize][2]);
  });
  root.addEventListener('keydown', e => {
    const handle = e.target.closest?.('[data-resize]');
    if (!handle || (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight')) return;
    e.preventDefault();
    e.stopPropagation();
    const side = handle.dataset.resize;
    const w = handle.parentElement.getBoundingClientRect().width;
    const grow = (e.key === 'ArrowRight') === (side === 'left');
    set(side, w + (grow ? 16 : -16));
  }, true);
  let raf = 0;
  window.addEventListener('resize', () => {
    if (raf) return;
    raf = requestAnimationFrame(() => {
      raf = 0;
      const r = room(readPanels());
      dotnetRef.invokeMethodAsync('OnRoom', r.width, r.left, r.right);
    });
  });
  return { ...room(state), leftCollapsed: state.leftCollapsed ?? null, leftCollapsedTight: state.leftCollapsedTight ?? null, rightCollapsed: state.rightCollapsed ?? null,
    leftTab: state.leftTab ?? 'add' };
}

/** Scroll an element into view inside its scrolling panel only (never the page). */
export function scrollIntoPanel(id) {
  const el = document.getElementById(id);
  const box = el?.closest('.panel-scroll');
  if (!el || !box) return;
  const e = el.getBoundingClientRect(), b = box.getBoundingClientRect();
  if (e.top < b.top + 8 || e.bottom > b.bottom - 8) box.scrollTop += e.top - b.top - b.height / 3;
}

/** Open a closed entry of the panel (a service, a hardware part) and scroll it into view. */
export function openInPanel(id) {
  const el = document.getElementById(id);
  if (!el) return;
  el.open = true;
  scrollIntoPanel(id);
}

/**
 * An entry of a list in the panel moved from `from` to before the one at `to` (the entries are `prefix0`, `prefix1`…): the open
 * ones move along, so the entry that was open stays open where it went.
 */
export function moveOpen(prefix, from, to) {
  const els = [];
  for (let el; (el = document.getElementById(prefix + els.length));) els.push(el);
  if (from < 0 || from >= els.length) return;
  const open = els.map(e => e.open);
  const [moved] = open.splice(from, 1);
  open.splice(to > from ? to - 1 : to, 0, moved);
  els.forEach((e, i) => { e.open = !!open[i]; });
}

/** Screen rectangle of the first element matching a selector (to place a hint next to it), or null. */
export function rectOf(selector) {
  const r = document.querySelector(selector)?.getBoundingClientRect();
  return r ? { left: r.left, top: r.top, right: r.right, bottom: r.bottom } : null;
}

// ---------------------------------------------------------------- shared diagram (viewer + secret-code unlock)

const EDIT_TOKEN_KEY = 'homelab-diagram.edit-token';
let collab = null;

function storedEditToken() {
  try { return localStorage.getItem(EDIT_TOKEN_KEY); } catch { return null; }
}

export async function collabConfig() {
  let cfg;
  try {
    const r = await fetch('api/config', { cache: 'no-store' });
    cfg = r.ok && (r.headers.get('content-type') ?? '').includes('json') ? await r.json() : null;
  } catch { return null; }
  if (cfg?.collab !== true) return null;
  return { enabled: true, token: storedEditToken() };
}

export function collabSaveToken(token) {
  try {
    if (token) localStorage.setItem(EDIT_TOKEN_KEY, token);
  } catch { /* storage blocked */ }
}

export function collabClearToken() {
  try { localStorage.removeItem(EDIT_TOKEN_KEY); } catch { /* storage blocked */ }
}

export function collabConnect(dotnetRef) {
  collabDisconnect();
  collab = { ref: dotnetRef, ws: null, delay: 1000, timer: 0, paused: false, open: null };
  const open = () => {
    collab.timer = 0;
    if (collab.paused || collab.ws) return;
    let ws;
    try { ws = new WebSocket(new URL('ws/collab', document.baseURI).href.replace(/^http/, 'ws')); } catch { return; }
    collab.ws = ws;
    ws.onopen = () => { collab.delay = 1000; collab.ref.invokeMethodAsync('OnCollabOpen'); };
    ws.onmessage = e => { if (typeof e.data === 'string') collab.ref.invokeMethodAsync('OnCollabMessage', e.data); };
    ws.onclose = () => {
      if (collab?.ws !== ws) return;
      collab.ws = null;
      collab.ref.invokeMethodAsync('OnCollabClosed');
      if (collab.paused) return;
      collab.timer = setTimeout(open, collab.delay);
      collab.delay = Math.min(collab.delay * 2, 15000);
    };
  };
  collab.open = open;
  open();
}

export function collabReconnect() {
  if (!collab) return;
  clearTimeout(collab.timer);
  collab.paused = false;
  collab.delay = 1000;
  const old = collab.ws;
  collab.ws = null;
  old?.close();
  collab.open?.();
}

export function collabDisconnect() {
  if (!collab) return;
  collab.paused = true;
  clearTimeout(collab.timer);
  const old = collab.ws;
  collab.ws = null;
  old?.close();
  collab = null;
}

export function collabSend(text) {
  if (collab?.ws?.readyState !== WebSocket.OPEN) return false;
  collab.ws.send(text);
  return true;
}
