// JIM JS interop helpers - small named functions for Blazor components to invoke.
// These exist so no component ever needs to evaluate a JavaScript string via "eval",
// which the site-wide Content Security Policy (script-src without 'unsafe-eval')
// deliberately blocks. Add new helpers here rather than reaching for eval.
window.jimInterop = {
    // Returns the current viewport width in CSS pixels.
    getWindowInnerWidth: function () {
        return window.innerWidth;
    },
    // Swaps the active theme stylesheet (the <link id="jim-theme"> element).
    setThemeStylesheet: function (href) {
        var el = document.getElementById('jim-theme');
        if (el) el.setAttribute('href', href);
    },
    // Adds or removes a class on <body>, e.g. jim-dark-mode or jim-hide-footer.
    setBodyClass: function (className, enabled) {
        document.body.classList.toggle(className, !!enabled);
    },
    // Whether the browser will let this page write to the clipboard at all. The Clipboard API is
    // gated on a secure context, so over plain HTTP navigator.clipboard is simply absent. Components
    // that offer a copy button ask this first so they can explain why it is unavailable rather than
    // presenting a button that silently does nothing.
    isClipboardAvailable: function () {
        return !!(window.isSecureContext && navigator.clipboard && navigator.clipboard.writeText);
    },
    // Writes text to the clipboard, reporting whether it worked rather than throwing. Used where the
    // caller needs to confirm the copy to the user (a password they are about to convey to someone),
    // so a failure must be visible instead of assumed.
    copyToClipboard: async function (text) {
        if (!window.jimInterop.isClipboardAvailable()) return false;
        try {
            await navigator.clipboard.writeText(text);
            return true;
        } catch {
            return false;
        }
    },
    // Best-effort clipboard clear, used when a dialog holding a secret closes. This cannot be relied
    // on: writing to the clipboard needs transient user activation, which closing a dialog may not
    // count as, and it does nothing about the operating system's own clipboard history. It is worth
    // attempting anyway, and worth being honest that it is not a guarantee.
    clearClipboard: async function () {
        if (!window.jimInterop.isClipboardAvailable()) return false;
        try {
            await navigator.clipboard.writeText('');
            return true;
        } catch {
            return false;
        }
    },
    // Updates parameters in the current URL's query string in place, without adding a history entry and without
    // telling Blazor. A virtualised list keeps its search, sort and scroll position in the URL so a refresh or a
    // shared link lands where the reader left off, and it updates that URL as the reader scrolls. NavigationManager
    // cannot be used for this: it raises a navigation, which re-runs the page's OnParametersSetAsync and so its
    // whole database load, on every scroll. replaceState is also the right history semantics here, because
    // scrolling a list is not somewhere the back button should return you to.
    // parameters maps a name to a value, an array of values (written as repeated parameters) or null (removed).
    // Only the names given are touched, and the merge happens here against the live URL: one page can have several
    // writers (the Operations Activity tab's toggles and filters beside its Completed list), and a writer rebuilding
    // the whole query from its own copy would drop whatever the others had written since.
    updateQueryString: function (parameters) {
        var query = new URLSearchParams(window.location.search);
        Object.keys(parameters || {}).forEach(function (name) {
            var value = parameters[name];
            query.delete(name);
            if (value === null || value === undefined) return;
            (Array.isArray(value) ? value : [value]).forEach(function (v) { query.append(name, v); });
        });
        var search = query.toString();
        var url = window.location.pathname + (search ? '?' + search : '') + window.location.hash;
        window.history.replaceState(window.history.state, '', url);
    },
    // Reads a textarea's or input's selection as [start, end] (UTF-16 offsets, the same units as a .NET string).
    // A collapsed selection is the caret. Used by <ExpressionEditor /> to insert text where the administrator is
    // typing rather than at the end.
    getTextSelection: function (element) {
        if (!element) return null;
        return [element.selectionStart, element.selectionEnd];
    },
    // Places a textarea's or input's selection and focuses it. When value is given and differs from the element's
    // current value it is applied first, so the selection lands in the text it was computed against even if the
    // render carrying that value has not reached the element yet; an identical value is left alone, because
    // assigning one moves the caret to the end in some browsers.
    setTextSelection: function (element, start, end, value) {
        if (!element) return;
        if (typeof value === 'string' && element.value !== value) element.value = value;
        element.focus();
        element.setSelectionRange(start, end);
    },
    // Selects one line of a textarea that does not scroll itself (the SQL Object Types JSON view's), and scrolls the
    // box around it so the line shows: a third of the way down when it was out of view, and from the start of the line.
    selectTextLine: function (element, scroller, start, end, line) {
        if (!element) return;
        element.focus({ preventScroll: true });
        element.setSelectionRange(start, end);
        if (!scroller) return;
        var lineHeight = parseFloat(getComputedStyle(element).lineHeight) || 20;
        var top = (line - 1) * lineHeight;
        if (top < scroller.scrollTop || top + lineHeight > scroller.scrollTop + scroller.clientHeight) {
            scroller.scrollTop = Math.max(0, top - scroller.clientHeight / 3);
        }
        scroller.scrollLeft = 0;
        scroller.scrollIntoView({ block: 'nearest' });
    },
    // Focuses a textarea or input and selects all its text, so Ctrl+C copies it at once: the Copy summary fallback,
    // offered when the browser refuses the clipboard. A dialog's focus trap takes focus as the dialog opens, which can
    // happen after this call, so focus is reclaimed the first time it moves elsewhere within the dialog; only while
    // the dialog is opening, so tabbing away afterwards is never undone.
    selectAllAndKeepFocus: function (element) {
        if (!element) return;
        var select = function () {
            element.focus();
            element.setSelectionRange(0, element.value.length);
        };
        select();
        var container = element.closest('[role="dialog"], .mud-dialog') || element.parentElement;
        if (!container) return;
        var reclaim = function (e) {
            if (e.target === element) return;
            container.removeEventListener('focusin', reclaim);
            select();
        };
        container.addEventListener('focusin', reclaim);
        setTimeout(function () { container.removeEventListener('focusin', reclaim); }, 1000);
    },
    // Keyboard movement through a picker's list of buttons (the Attribute Flow dialog's Insert attribute menu): the
    // filter box is first, then every enabled item matching itemSelector, in DOM order. ArrowDown and ArrowUp move
    // between them (ArrowUp from the first item returns to the filter), and Enter in the filter chooses the first
    // item. Read from the DOM on every key, so it always walks exactly the items on show, whatever the filter
    // left. Tab and Shift+Tab need nothing: the items are real buttons in the same order. Attached once per element.
    listKeyboard: function (container, itemSelector) {
        if (!container || container.jimListKeyboard) return;
        container.jimListKeyboard = true;
        container.addEventListener('keydown', function (event) {
            var input = container.querySelector('input');
            var items = Array.prototype.slice.call(container.querySelectorAll(itemSelector + ':not([disabled])'));
            var index = items.indexOf(document.activeElement);
            if (event.key === 'ArrowDown') {
                event.preventDefault();
                var next = items[index + 1] || items[0];
                if (next) next.focus();
            } else if (event.key === 'ArrowUp') {
                event.preventDefault();
                if (index <= 0) { if (input) input.focus(); } else { items[index - 1].focus(); }
            } else if (event.key === 'Enter' && document.activeElement === input && items.length > 0) {
                event.preventDefault();
                items[0].click();
            }
        });
    }
};

// Scroll tracking for virtualised lists. Kept apart from jimInterop because these helpers hold per-element
// state (a listener and its debounce timer) that has to be released when the component goes away.
window.jimVirtualList = {
    _observed: {},
    _fitted: {},
    // Gives a virtualised list's scroll container a height CEILING so a long list ends with the page footer
    // at the bottom of the viewport, with the same breathing room below the footer as it has above it (its own
    // top margin), and keeps that true as the window resizes. It is a ceiling, not a fixed height: a list of a
    // few rows collapses to its content like an ordinary table, with the footer following it up the page.
    // Measuring where the footer actually lands, rather than each page carrying a hand-tuned constant, is what
    // makes long lists end in the same place whatever header, filter and breadcrumb chrome sits above the grid.
    fit: function (selector) {
        window.jimVirtualList.unfit(selector);
        var element = document.querySelector(selector);
        if (!element) return false;

        var entry = { element: element, timer: null };
        entry.apply = function () {
            var footer = document.querySelector('.jim-page-footer');
            // A dialog is its own window onto the page: it is positioned against the viewport, scrolls its own
            // body, and the page footer behind it describes geometry the dialog has no relationship with. A grid
            // in one takes a readable share of the viewport instead of measuring anything.
            var inDialog = !!element.closest('.mud-dialog');
            // A grid that starts below the fold cannot be sized against a viewport it is not in: the measurement
            // below goes to nothing and the grid collapses to its floor. Such a grid takes the same readable
            // share, which is what the reader sees once they scroll to it.
            var readableShare = Math.min(480, Math.round(window.innerHeight * 0.6));
            // A couple of passes, because changing the ceiling can re-wrap content and move the measurements.
            for (var i = 0; i < 3; i++) {
                var gap = footer ? parseFloat(window.getComputedStyle(footer).marginTop) || 20 : 20;
                var rect = element.getBoundingClientRect();
                var ceiling;
                if (inDialog) {
                    ceiling = readableShare;
                } else {
                    // Everything between the container's bottom edge and the footer's bottom edge moves with the
                    // container, so their distance is the same however tall the container is; the ceiling is what
                    // remains of the viewport after the chrome above the container and that fixed tail below it.
                    // Measured in viewport coordinates throughout: getBoundingClientRect is already viewport
                    // relative, so adding the page's scroll offset (as this once did) shrank every grid on a page
                    // long enough to scroll, which is every page holding a grid among other content.
                    var below = footer ? footer.getBoundingClientRect().bottom - rect.bottom : 0;
                    ceiling = Math.round(window.innerHeight - Math.max(0, rect.top) - below - gap);
                    if (ceiling < 240) ceiling = readableShare;
                }
                var current = parseFloat(element.style.maxHeight) || 0;
                if (Math.abs(ceiling - current) < 1) break;
                element.style.maxHeight = ceiling + 'px';
            }
        };
        // Once per animation frame, not debounced: a debounce held the ceiling at its old value for as long as a
        // window was being dragged and then snapped it into place after the drag stopped, so the grid visibly lagged
        // the window it sits in. apply() is a few rect reads and at most three writes, well inside a frame.
        entry.handler = function () {
            if (entry.timer) return;
            entry.timer = window.requestAnimationFrame(function () {
                entry.timer = null;
                entry.apply();
            });
        };

        entry.apply();
        window.addEventListener('resize', entry.handler);
        // The page keeps moving after the grid appears: filter summaries and alerts render above it as their
        // data arrives, and a one-shot measurement goes stale the moment they do. Watching the document's own
        // height re-fits whenever anything moves the footer; this converges rather than looping, because a fit
        // that already holds computes a delta of zero and writes nothing.
        entry.observer = new ResizeObserver(entry.handler);
        entry.observer.observe(document.body);
        window.jimVirtualList._fitted[selector] = entry;
        return true;
    },
    // Releases the resize listener fit registered. Deliberately separate from stop(): observe() replaces the
    // scroll listener via stop() while the fit must live on, so the two lifecycles cannot share a teardown.
    unfit: function (selector) {
        var entry = window.jimVirtualList._fitted[selector];
        if (!entry) return;

        if (entry.timer) window.cancelAnimationFrame(entry.timer);
        window.removeEventListener('resize', entry.handler);
        if (entry.observer) entry.observer.disconnect();
        delete window.jimVirtualList._fitted[selector];
    },
    // The height a rendered row actually occupies, which is what an index has to be derived from. The grid tells
    // the virtualiser an ItemSize, but that is an estimate: padding, a chip, a two-line cell and the theme's own
    // spacing all land on top of it, and a row set out at 50 renders at 56. Deriving an index from the estimate
    // put every deep link and every restored position out by the difference (a twelfth of the list, and growing
    // with how far down it was). Measured off a real row, falling back to the estimate before any row exists.
    measuredRowHeight: function (element, estimate) {
        var rows = element.querySelectorAll('tbody tr');
        for (var i = 0; i < rows.length; i++) {
            var height = rows[i].getBoundingClientRect().height;
            // A virtualiser brackets its rows with spacer rows sized to the scroll area, so anything absurdly
            // tall is the spacer rather than a row; anything at zero is not laid out yet.
            if (height > 8 && height < 400) return height;
        }
        return estimate;
    },
    // Reports the index of the first visible row back to .NET as the reader scrolls, debounced so a flick
    // through a long list produces one call rather than hundreds. Every row is the same height, which is what
    // makes an index derivable from scrollTop at all; see measuredRowHeight for where that height comes from.
    observe: function (selector, dotNetRef, rowHeight, debounceMs) {
        window.jimVirtualList.stop(selector);
        var element = document.querySelector(selector);
        if (!element || !rowHeight) return false;

        var entry = { element: element, timer: null };
        entry.handler = function () {
            if (entry.timer) window.clearTimeout(entry.timer);
            entry.timer = window.setTimeout(function () {
                var row = Math.max(0, Math.round(element.scrollTop / window.jimVirtualList.measuredRowHeight(element, rowHeight)));
                // The circuit can go away between the scroll and the timer firing; there is nothing to recover
                // from that, and throwing here would surface in the browser console for no one's benefit.
                dotNetRef.invokeMethodAsync('OnFirstVisibleRowChanged', row).catch(function () { });
            }, debounceMs);
        };

        element.addEventListener('scroll', entry.handler, { passive: true });
        window.jimVirtualList._observed[selector] = entry;
        return true;
    },
    // Scrolls to a row once that row exists to scroll to, reporting whether it got there.
    //
    // The waiting is the point. A virtualiser sizes its scroll area from the total row count, which arrives with
    // the first window of data, so at the moment a restoring page asks for row 3868 the container is either absent
    // or only a screen tall, and setting scrollTop is silently clamped to the current bottom. Blazor gives no
    // convenient re-render to retry on either: the grid loading its data does not re-render the page hosting it.
    // Polling here keeps that patience next to the DOM state it is waiting for, and gives the caller one definitive
    // answer instead of an attempt it has to second-guess.
    //
    // Giving up is a real outcome, not a failure to handle: a link may name a row that no longer exists because the
    // match set has shrunk since it was shared, and the reader should land at the top rather than nowhere.
    scrollToRow: async function (selector, row, rowHeight, timeoutMs) {
        if (!rowHeight) return false;

        var deadline = Date.now() + (timeoutMs || 5000);

        for (;;) {
            var element = document.querySelector(selector);
            // Measured per attempt, not once: the first attempts run before any row is laid out, when there is
            // nothing to measure and the estimate is all there is.
            var target = element ? row * window.jimVirtualList.measuredRowHeight(element, rowHeight) : 0;
            if (element && target <= element.scrollHeight - element.clientHeight) {
                element.scrollTop = target;
                return true;
            }
            if (Date.now() >= deadline) return false;
            await new Promise(function (resolve) { window.setTimeout(resolve, 100); });
        }
    },
    stop: function (selector) {
        var entry = window.jimVirtualList._observed[selector];
        if (!entry) return;

        if (entry.timer) window.clearTimeout(entry.timer);
        entry.element.removeEventListener('scroll', entry.handler);
        delete window.jimVirtualList._observed[selector];
    }
};

// Measures the Operations Activity tab's Queued section (#2549) so it can show as many rows as fit while In progress
// stays in view. Reports on attach and again after the window is resized, never as data arrives, so rows do not come
// and go under a reader. Positions are measured from the top of the document, not the viewport: the question is how
// the page lays out on arrival, whatever the reader has scrolled to since.
window.jimQueueRows = {
    // Keyed by the tbody's id rather than the element: the element is gone by the time .NET asks for its listener
    // to be released (the render that removed it is what prompts the release), and an id still names the entry.
    _observed: new Map(),
    observe: function (elementId, dotNetRef, debounceMs) {
        var element = document.getElementById(elementId);
        if (!element) return;
        window.jimQueueRows.stop(elementId);

        var report = function () {
            var rows = element.querySelectorAll('tr.jim-activity-row');
            var rowHeight = rows.length ? rows[rows.length - 1].getBoundingClientRect().height : 0;
            var top = element.getBoundingClientRect().top + window.scrollY;
            dotNetRef.invokeMethodAsync('OnQueueMeasured', window.innerHeight, top, rowHeight).catch(function () { });
        };
        var entry = { timer: null };
        entry.handler = function () {
            if (entry.timer) window.clearTimeout(entry.timer);
            entry.timer = window.setTimeout(report, debounceMs || 150);
        };

        window.addEventListener('resize', entry.handler, { passive: true });
        window.jimQueueRows._observed.set(elementId, entry);
        report();
    },
    stop: function (elementId) {
        var entry = window.jimQueueRows._observed.get(elementId);
        if (!entry) return;

        if (entry.timer) window.clearTimeout(entry.timer);
        window.removeEventListener('resize', entry.handler);
        window.jimQueueRows._observed.delete(elementId);
    }
};

// The causality Table view's drag-resizable nav column. The live width lives entirely in the DOM (a
// --tv-nav-width custom property on the panel element the grid reads via var(--tv-nav-width, 240px)),
// never round-tripped through Blazor: a per-pixel SignalR message while dragging would lag visibly.
// Keyed by the handle element (not a selector) because bUnit and the component both already hold
// ElementReferences, and a selector would have to be unique per panel on a page that could show more
// than one causality panel.
window.jimTableViewResizer = {
    _attached: new Map(),
    // Clamps a candidate width between minPx and maxFraction of the panel's own current width.
    _clamp: function (panel, width, minPx, maxFraction) {
        var max = Math.max(minPx, Math.round(panel.getBoundingClientRect().width * maxFraction));
        return Math.min(Math.max(Math.round(width), minPx), max);
    },
    _currentWidth: function (panel, minPx) {
        var nav = panel.querySelector('.tv-nav');
        return nav ? nav.getBoundingClientRect().width : minPx;
    },
    // Wires pointer-drag resizing and a double-click reset onto handle. setPointerCapture means every
    // subsequent pointer event targets handle directly until release, wherever the pointer physically
    // travels, so one set of listeners on the handle itself is enough; no document-level listener needed.
    attach: function (handle, panel, minPx, maxFraction) {
        window.jimTableViewResizer.detach(handle);
        if (!handle || !panel) return false;

        var self = window.jimTableViewResizer;
        var state = { dragging: false, startX: 0, startWidth: 0 };

        var entry = {
            onPointerDown: function (e) {
                if (typeof e.button === 'number' && e.button !== 0) return;
                state.dragging = true;
                state.startX = e.clientX;
                state.startWidth = self._currentWidth(panel, minPx);
                handle.setPointerCapture(e.pointerId);
                e.preventDefault();
            },
            onPointerMove: function (e) {
                if (!state.dragging) return;
                var width = self._clamp(panel, state.startWidth + (e.clientX - state.startX), minPx, maxFraction);
                panel.style.setProperty('--tv-nav-width', width + 'px');
            },
            onPointerUp: function (e) {
                state.dragging = false;
                if (handle.hasPointerCapture(e.pointerId)) handle.releasePointerCapture(e.pointerId);
            },
            // Removing the property lets the grid's var(--tv-nav-width, 240px) fallback take back over,
            // so the default only needs stating once, in the CSS.
            onDoubleClick: function () {
                panel.style.removeProperty('--tv-nav-width');
            }
        };

        handle.addEventListener('pointerdown', entry.onPointerDown);
        handle.addEventListener('pointermove', entry.onPointerMove);
        handle.addEventListener('pointerup', entry.onPointerUp);
        handle.addEventListener('pointercancel', entry.onPointerUp);
        handle.addEventListener('dblclick', entry.onDoubleClick);

        self._attached.set(handle, entry);
        return true;
    },
    // Moves the handle by deltaPx (negative to shrink), for the keyboard equivalent of a drag.
    nudge: function (panel, deltaPx, minPx, maxFraction) {
        if (!panel) return false;
        var self = window.jimTableViewResizer;
        var width = self._clamp(panel, self._currentWidth(panel, minPx) + deltaPx, minPx, maxFraction);
        panel.style.setProperty('--tv-nav-width', width + 'px');
        return true;
    },
    detach: function (handle) {
        var entry = window.jimTableViewResizer._attached.get(handle);
        if (!entry) return;

        handle.removeEventListener('pointerdown', entry.onPointerDown);
        handle.removeEventListener('pointermove', entry.onPointerMove);
        handle.removeEventListener('pointerup', entry.onPointerUp);
        handle.removeEventListener('pointercancel', entry.onPointerUp);
        handle.removeEventListener('dblclick', entry.onDoubleClick);
        window.jimTableViewResizer._attached.delete(handle);
    }
};

// The causality Table view's drag-resizable table columns (#1519 Table view fix 10), alongside
// jimTableViewResizer above. Unlike the nav's single handle, a grip exists per header cell and Blazor
// re-renders the header row on every sort/selection change, so listeners are delegated onto the table
// itself (attached once) rather than onto each grip; a grip re-rendered under the same table keeps
// working with no re-attach. The table starts in ordinary auto layout: only the first drag or nudge
// snapshots every header's current width onto its <col> and switches the table into table-layout: fixed
// (see the CSS), because a fixed layout only honours <col> widths once the table itself has an explicit
// width, so that width is kept in step with the sum of the columns on every change.
window.jimTableViewColumnResizer = {
    _attached: new Map(),
    _headerCells: function (table) {
        var row = table.tHead && table.tHead.rows.length ? table.tHead.rows[0] : null;
        return row ? Array.prototype.slice.call(row.cells) : [];
    },
    _cols: function (table) {
        var group = table.querySelector('colgroup');
        return group ? Array.prototype.slice.call(group.children) : [];
    },
    _sumWidth: function (table) {
        var cols = window.jimTableViewColumnResizer._cols(table);
        var total = 0;
        for (var i = 0; i < cols.length; i++) total += parseFloat(cols[i].style.width) || 0;
        return total;
    },
    // Snapshots every header's rendered width onto its <col> the first time this table is resized, so
    // table-layout: fixed has something to honour; a no-op on every call after the first.
    _ensureFixed: function (table) {
        if (table.classList.contains('tv-cols-fixed')) return;
        var self = window.jimTableViewColumnResizer;
        var ths = self._headerCells(table);
        var cols = self._cols(table);
        var total = 0;
        for (var i = 0; i < ths.length && i < cols.length; i++) {
            var width = Math.round(ths[i].getBoundingClientRect().width);
            cols[i].style.width = width + 'px';
            total += width;
        }
        table.classList.add('tv-cols-fixed');
        table.style.width = total + 'px';
    },
    _columnIndex: function (table, grip) {
        var th = grip.closest('th');
        if (!th) return -1;
        return window.jimTableViewColumnResizer._headerCells(table).indexOf(th);
    },
    // Widens/narrows one column by deltaPx (negative to shrink), clamped to minPx with no maximum, and
    // keeps the table's own width equal to the sum of its columns.
    _resizeColumn: function (table, columnIndex, deltaPx, minPx) {
        var self = window.jimTableViewColumnResizer;
        self._ensureFixed(table);
        var cols = self._cols(table);
        if (columnIndex < 0 || columnIndex >= cols.length) return;
        var current = parseFloat(cols[columnIndex].style.width) || 0;
        cols[columnIndex].style.width = Math.max(minPx, Math.round(current + deltaPx)) + 'px';
        table.style.width = self._sumWidth(table) + 'px';
    },
    // Wires delegated pointer-drag resizing and a double-click reset onto the table once; e.target is
    // checked against '.tv-col-grip' on every event, so grips Blazor re-renders keep working unattended.
    attach: function (table, minPx) {
        window.jimTableViewColumnResizer.detach(table);
        if (!table) return false;

        var self = window.jimTableViewColumnResizer;
        var state = { dragging: false, columnIndex: -1, startX: 0, startWidth: 0 };

        var entry = {
            onPointerDown: function (e) {
                var grip = e.target.closest && e.target.closest('.tv-col-grip');
                if (!grip || !table.contains(grip)) return;
                if (typeof e.button === 'number' && e.button !== 0) return;

                var columnIndex = self._columnIndex(table, grip);
                if (columnIndex < 0) return;

                self._ensureFixed(table);
                var cols = self._cols(table);
                state.dragging = true;
                state.columnIndex = columnIndex;
                state.startX = e.clientX;
                state.startWidth = parseFloat(cols[columnIndex].style.width) || 0;
                grip.setPointerCapture(e.pointerId);
                e.preventDefault();
            },
            onPointerMove: function (e) {
                if (!state.dragging) return;
                var cols = self._cols(table);
                var width = Math.max(minPx, Math.round(state.startWidth + (e.clientX - state.startX)));
                cols[state.columnIndex].style.width = width + 'px';
                table.style.width = self._sumWidth(table) + 'px';
            },
            onPointerUp: function (e) {
                state.dragging = false;
                var grip = e.target.closest && e.target.closest('.tv-col-grip');
                if (grip && grip.hasPointerCapture(e.pointerId)) grip.releasePointerCapture(e.pointerId);
            },
            onDoubleClick: function (e) {
                var grip = e.target.closest && e.target.closest('.tv-col-grip');
                if (!grip || !table.contains(grip)) return;
                self.reset(table);
            }
        };

        table.addEventListener('pointerdown', entry.onPointerDown);
        table.addEventListener('pointermove', entry.onPointerMove);
        table.addEventListener('pointerup', entry.onPointerUp);
        table.addEventListener('pointercancel', entry.onPointerUp);
        table.addEventListener('dblclick', entry.onDoubleClick);

        self._attached.set(table, entry);
        return true;
    },
    // The keyboard equivalent of a drag: moves one column by deltaPx (negative to shrink).
    nudge: function (table, columnIndex, deltaPx, minPx) {
        if (!table) return false;
        window.jimTableViewColumnResizer._resizeColumn(table, columnIndex, deltaPx, minPx);
        return true;
    },
    // Removes tv-cols-fixed, every <col>'s inline width and the table's own inline width, so the CSS
    // defaults (auto layout, 100% width) take back over. No width is persisted anywhere.
    reset: function (table) {
        if (!table) return;
        var cols = window.jimTableViewColumnResizer._cols(table);
        for (var i = 0; i < cols.length; i++) cols[i].style.removeProperty('width');
        table.classList.remove('tv-cols-fixed');
        table.style.removeProperty('width');
    },
    detach: function (table) {
        var entry = window.jimTableViewColumnResizer._attached.get(table);
        if (!entry) return;

        table.removeEventListener('pointerdown', entry.onPointerDown);
        table.removeEventListener('pointermove', entry.onPointerMove);
        table.removeEventListener('pointerup', entry.onPointerUp);
        table.removeEventListener('pointercancel', entry.onPointerUp);
        table.removeEventListener('dblclick', entry.onDoubleClick);
        window.jimTableViewColumnResizer._attached.delete(table);
    }
};

// Brings an element into view: a panel opened beneath the control that opened it (a Full Synchronisation preview's
// one-object view, #1530), which would otherwise appear below the fold with nothing saying it had.
window.jimScrollIntoView = function (element) {
    if (element && element.scrollIntoView) {
        element.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
};

// The expression editor's suggestions and signature help (#2053). Reports the caret to the component as the text is
// typed (typed = true, which may open suggestions) or the caret moves (typed = false, signature help only), and while
// the component marks its suggestions open (data-assist-open), holds back the keys that work them so the textarea does
// not also act on them: the arrows, Enter, Tab and Escape.
window.jimExpressionAssist = {
    attach: function (textarea, component) {
        if (!textarea || textarea._jimAssist) return;
        var report = function (typed) {
            component.invokeMethodAsync('OnCaretMoved', textarea.value, textarea.selectionStart, textarea.selectionEnd, typed)
                .catch(function () { /* the component has gone */ });
        };
        var handlers = {
            input: function () { report(true); },
            click: function () { report(false); },
            keyup: function (e) {
                if (textarea.dataset.assistOpen === 'true') return;
                if (['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End'].indexOf(e.key) >= 0) report(false);
            },
            keydown: function (e) {
                if (textarea.dataset.assistOpen !== 'true' || e.shiftKey || e.ctrlKey || e.altKey || e.metaKey) return;
                if (['ArrowDown', 'ArrowUp', 'Enter', 'Tab', 'Escape'].indexOf(e.key) < 0) return;
                e.preventDefault();
                e.stopPropagation();
                component.invokeMethodAsync('OnAssistKey', e.key).catch(function () { /* the component has gone */ });
            },
            blur: function () {
                component.invokeMethodAsync('OnAssistBlur').catch(function () { /* the component has gone */ });
            }
        };
        Object.keys(handlers).forEach(function (name) { textarea.addEventListener(name, handlers[name]); });
        textarea._jimAssist = handlers;
    },
    // Puts a chosen suggestion in place of what was typed for it, keeping anything typed since, and raises input so
    // the binding commits the result. False, and nothing changed, when the text it would replace is no longer there.
    insert: function (textarea, start, end, expected, text) {
        if (!textarea || textarea.value.substring(start, end) !== expected) return false;
        // The caret goes after the insert, or where it was if keys typed since have moved it on.
        var caret = Math.max(textarea.selectionEnd, end) + text.length - (end - start);
        textarea.focus();
        textarea.setRangeText(text, start, end);
        textarea.setSelectionRange(caret, caret);
        textarea.dispatchEvent(new Event('input', { bubbles: true }));
        return true;
    },
    detach: function (textarea) {
        if (!textarea || !textarea._jimAssist) return;
        var handlers = textarea._jimAssist;
        Object.keys(handlers).forEach(function (name) { textarea.removeEventListener(name, handlers[name]); });
        delete textarea._jimAssist;
    }
};

// Compact-when-crowded tables (VirtualisedDataGrid's CompactWhenCrowded). A table's Outcomes and Initiated By chips
// shed their text, keeping their icons and tags, the moment the table's full-size contents would overflow its
// container. A fixed breakpoint cannot decide this: how wide the Outcomes column needs to be depends on the rows (one
// import chip, or eleven synchronisation chips), so a fixed width collapses too early for quiet runs and too late for
// busy ones. The state is a data attribute rather than a class because Blazor owns the container's class list and
// would overwrite a class on its next render; it never touches an attribute it did not render.
window.jimCompactFit = {
    _watched: {},
    watch: function (selector) {
        window.jimCompactFit.unwatch(selector);
        var element = document.querySelector(selector);
        if (!element) return false;

        // Two stages, so a table gives up as little as it must: stage 1 drops the figures from outcome chips (and the
        // text from any other jim-compact-chip), stage 2 also cuts initiator chips to their tag. One busy run's outcomes
        // are usually what overflows, and stripping every initiator's name for that alone threw away detail that
        // still fitted.
        var maxLevel = 2;
        var entry = { element: element, frame: null, level: 0, enteredAt: [] };
        // Crowded when the table overflows its container, or, in a fixed-layout table (which keeps to its container
        // and clips instead), when a cell marked jim-compact-fit-cell holds more than its column's width.
        var crowded = function () {
            if (element.scrollWidth > element.clientWidth + 1) return true;
            var cells = element.querySelectorAll('.jim-compact-fit-cell');
            for (var i = 0; i < cells.length; i++) {
                if (cells[i].scrollWidth > cells[i].clientWidth + 1) return true;
            }
            return false;
        };
        // A page can group several tables into one compact state (data-jim-compact-scope on an ancestor): the
        // Operations page's Queued and In Progress tables are fixed-layout, which clip rather than overflow, so they
        // follow the Completed grid's decision rather than making their own.
        var scope = element.closest('[data-jim-compact-scope]');
        var setLevel = function (level) {
            entry.level = level;
            [element, scope].forEach(function (target) {
                if (!target) return;
                if (level > 0) target.setAttribute('data-jim-compact', String(level));
                else target.removeAttribute('data-jim-compact');
            });
        };
        entry.apply = function () {
            var width = element.clientWidth;
            // Sticky: a stage holds until the table is wider than where it was entered, so a busy row scrolling in and
            // out of the window cannot flip the table back and forth. Past that width, try the stage below; if the
            // table overflows there after all, return to this stage and remember the new width.
            while (entry.level > 0 && width > entry.enteredAt[entry.level - 1]) {
                var level = entry.level;
                setLevel(level - 1);
                if (crowded()) {
                    setLevel(level);
                    entry.enteredAt[level - 1] = width;
                    break;
                }
                entry.enteredAt.length = level - 1;
            }
            while (entry.level < maxLevel && crowded()) {
                setLevel(entry.level + 1);
                entry.enteredAt[entry.level - 1] = width;
            }
        };
        // Once per animation frame. Trying the full-size layout, measuring and settling all happen inside one frame,
        // so the reader never sees the table flash full size.
        entry.handler = function () {
            if (entry.frame) return;
            entry.frame = window.requestAnimationFrame(function () {
                entry.frame = null;
                entry.apply();
            });
        };

        entry.setLevel = setLevel;
        entry.apply();
        // The container's width changes with the window, the nav drawer and the side panel; its rows change as the
        // virtualiser loads windows while the reader scrolls. Either can be the thing that stops the table fitting.
        entry.resizeObserver = new ResizeObserver(entry.handler);
        entry.resizeObserver.observe(element);
        entry.mutationObserver = new MutationObserver(entry.handler);
        entry.mutationObserver.observe(element, { childList: true, subtree: true });
        window.jimCompactFit._watched[selector] = entry;
        return true;
    },
    unwatch: function (selector) {
        var entry = window.jimCompactFit._watched[selector];
        if (!entry) return;

        if (entry.frame) window.cancelAnimationFrame(entry.frame);
        entry.setLevel(0);
        entry.resizeObserver.disconnect();
        entry.mutationObserver.disconnect();
        delete window.jimCompactFit._watched[selector];
    }
};

// Titles that only repeat what is on screen. Text that can be clipped (a one-line cell, a chip's name) or hidden (a
// crowded list's chips, see jimCompactFit) carries itself as its title, so nothing is ever unreachable; but while all
// of it is showing, that title is a tooltip saying what the reader is already reading. As the pointer arrives, this
// withholds such a title, and gives it back once its text is clipped or hidden. A title saying anything more than its
// element's text is never touched. It is decided on hover, not when rendered, because only the browser knows what fits.
window.jimRedundantTitles = {
    // Element -> the title withheld from it, or the title it had before its chip's name was added to it.
    _withheld: new WeakMap(),
    _extended: new WeakMap(),
    // Compared without spaces or the punctuation that joins a chip's or cell's parts ("person: Sienna Quinn").
    _comparable: function (text) {
        return (text || '').replace(/[\s():\u00b7]/g, '').toLowerCase();
    },
    // What the element says, less its glyphs (aria-hidden, or a chip's avatar), whether or not every part is showing.
    _text: function (element) {
        var text = '';
        element.childNodes.forEach(function (node) {
            if (node.nodeType === Node.TEXT_NODE) text += node.nodeValue;
            else if (node instanceof HTMLElement && !node.matches('[aria-hidden="true"], .mud-avatar')) text += window.jimRedundantTitles._text(node);
        });
        return text;
    },
    _isHidden: function (element) {
        return element.getClientRects().length === 0;
    },
    _isClipped: function (element) {
        return element.clientWidth > 0
            && (element.scrollWidth > element.clientWidth + 1 || element.scrollHeight > element.clientHeight + 1)
            && getComputedStyle(element).overflowX !== 'visible';
    },
    // 'hidden' if any of the element's text is not rendered, else 'clipped' if any is cut off, else null.
    _missing: function (element) {
        var self = window.jimRedundantTitles;
        var parts = [element].concat(Array.from(element.querySelectorAll('*')))
            .filter(function (part) { return part instanceof HTMLElement && self._text(part).trim() !== ''; });
        if (parts.some(self._isHidden)) return 'hidden';
        // A cell clips its content without being part of it, so the box just outside counts too.
        if (element.parentElement) parts.push(element.parentElement);
        return parts.some(self._isClipped) ? 'clipped' : null;
    },
    _update: function (element) {
        var self = window.jimRedundantTitles;
        var title = element.getAttribute('title') || self._withheld.get(element);
        if (!title) return;
        // Also drops a withheld title the element has since been re-rendered away from.
        if (self._comparable(title) !== self._comparable(self._text(element))) {
            self._withheld.delete(element);
            return;
        }
        if (self._missing(element)) {
            self._withheld.delete(element);
            element.setAttribute('title', title);
        } else {
            self._withheld.set(element, title);
            element.removeAttribute('title');
        }
    },
    // A crowded list cuts a chip to its glyph, whose own title (what the glyph stands for) would hide the chip's. Say
    // both there: "API Key", then the key's name.
    _updateGlyph: function (glyph) {
        var self = window.jimRedundantTitles;
        var chip = glyph.closest('.jim-system-rule-chip-part, .jim-object-chip');
        var extended = self._extended.get(glyph);
        var kind = extended && glyph.getAttribute('title') === extended.shown ? extended.kind : glyph.getAttribute('title');
        var name = chip && self._missing(chip) === 'hidden' ? chip.getAttribute('title') : null;
        var shown = name && name !== kind ? kind + '\n' + name : kind;
        if (shown === glyph.getAttribute('title')) return;
        self._extended.set(glyph, { kind: kind, shown: shown });
        glyph.setAttribute('title', shown);
    },
    handler: function (event) {
        var self = window.jimRedundantTitles;
        for (var element = event.target; element instanceof Element && element !== document.body; element = element.parentElement) {
            if (element instanceof HTMLElement) self._update(element);
        }
        var glyph = event.target instanceof Element ? event.target.closest('.jim-object-chip-glyph[title]') : null;
        if (glyph) self._updateGlyph(glyph);
    }
};
document.addEventListener('mouseover', window.jimRedundantTitles.handler, { passive: true });
