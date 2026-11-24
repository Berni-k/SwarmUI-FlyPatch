/** The FlyPatch editor: a large modal with a highlighted script editor, saved-script handling, and a live workflow preview. */
class FlyPatchEditor {
    constructor() {
        /** The modal element, built on first open. */
        this.modal = null;
        /** The script being edited: {text, name, settings, savedText, apply(text, name)} (see open). */
        this.target = null;
        /** Name of the saved script currently open, or '' for a new script. */
        this.currentFile = '';
        /** Text of the current file as last loaded/saved (for the unsaved-changes marker). */
        this.fileText = '';
        /** Node class info from the server, or null until loaded. */
        this.nodeClasses = null;
        /** Debounce timer for live previews. */
        this.previewTimer = null;
        /** Sequence number of the latest preview request (older responses are ignored). */
        this.previewSeq = 0;
        /** Line of the current error, or 0. */
        this.errorLine = 0;
        /** Small placeholder image (data URL) that stands in for big images in preview requests, made on first use. */
        this.placeholderImage = null;
    }

    /** Builds the modal DOM. */
    build() {
        let html = `
        <div class="modal flypatch-modal" tabindex="-1" role="dialog" id="flypatch_editor_modal" data-bs-backdrop="static" data-bs-keyboard="false">
            <div class="modal-dialog flypatch-modal-dialog" role="document">
                <div class="modal-content flypatch-modal-content">
                    <div class="flypatch-topbar">
                        <span class="flypatch-title">FlyPatch Editor</span>
                        <select class="flypatch-file-select" title="Saved scripts. Choose one to load it, or (New script) to start a new one."></select>
                        <input type="text" class="auto-input-text flypatch-name-input" placeholder="New script name..." title="Name for the new script. Use / for subfolders.">
                        <button class="basic-button flypatch-save-button" title="Save to disk (Ctrl+S)">Save</button>
                        <button class="basic-button flypatch-saveas-button" title="Save as a new script">Save As</button>
                        <button class="basic-button flypatch-delete-button" title="Delete this saved script">Delete</button>
                        <span class="flypatch-file-status"></span>
                        <span class="flypatch-spacer"></span>
                        <button class="basic-button flypatch-apply-button" title="Put this script into the FlyPatch Script parameter and close">Apply &amp; Close</button>
                        <button class="basic-button flypatch-close-button" title="Close without changing the parameter">Close</button>
                    </div>
                    <div class="flypatch-panes">
                        <div class="flypatch-left">
                            <div class="flypatch-editor-area">
                                <div class="flypatch-gutter"><div class="flypatch-gutter-inner"></div></div>
                                <div class="flypatch-editor-host"><textarea class="flypatch-editor-textarea" wrap="off" spellcheck="false" autocomplete="off" placeholder="# Type your FlyPatch script here"></textarea></div>
                            </div>
                            <div class="flypatch-messages"></div>
                        </div>
                        <div class="flypatch-right">
                            <div class="flypatch-wf-toolbar">
                                <label class="flypatch-live-label" title="Show the workflow with the patch applied (untick to see Swarm's original workflow)"><input type="checkbox" class="flypatch-patched-check" checked> Patched</label>
                                <label class="flypatch-live-label" title="Re-generate the preview shortly after each edit"><input type="checkbox" class="flypatch-live-check" checked> Live</label>
                                <button class="basic-button flypatch-refresh-button" title="Re-generate the preview (Ctrl+Enter)">Refresh</button>
                                <input type="text" class="auto-input-text flypatch-wf-filter" placeholder="Filter nodes...">
                                <span class="flypatch-wf-stats"></span>
                                <span class="flypatch-line-info" title="Nodes the line at the cursor works on (click to scroll to them)"></span>
                            </div>
                            <div class="flypatch-wf-scroll"></div>
                            <div class="flypatch-wf-footer">
                                <button class="basic-button flypatch-add-node-button" title="Search for a node class and insert a line that creates it">+ Add node</button>
                                <button class="basic-button flypatch-diff-button" title="Compare a workflow you changed in ComfyUI with Swarm's, and get a patch for the differences">Diff workflow</button>
                                <button class="basic-button flypatch-comfy-button" title="Load the workflow shown here (patched or original) into the Comfy Workflow tab">To ComfyUI</button>
                                <span class="flypatch-wf-hint">Tip: the wrench on a node, input or output inserts a patch line for it at the cursor.</span>
                            </div>
                        </div>
                    </div>
                </div>
            </div>
        </div>`;
        let holder = document.createElement('div');
        holder.innerHTML = html;
        this.modal = holder.firstElementChild;
        document.body.appendChild(this.modal);
        let q = sel => this.modal.querySelector(sel);
        this.fileSelect = q('.flypatch-file-select');
        this.nameInput = q('.flypatch-name-input');
        this.fileStatus = q('.flypatch-file-status');
        this.textarea = q('.flypatch-editor-textarea');
        this.gutterInner = q('.flypatch-gutter-inner');
        this.messages = q('.flypatch-messages');
        this.statsElem = q('.flypatch-wf-stats');
        this.liveCheck = q('.flypatch-live-check');
        this.autocomplete = new FlyPatchAutocomplete(this.textarea, q('.flypatch-editor-host'), () => this.nodeClasses, () => this.workflowClasses());
        this.highlight = new FlyPatchHighlightBox(this.textarea, () => this.onTextChanged());
        this.autocomplete.host = this.highlight.wrap;
        this.highlight.wrap.appendChild(this.autocomplete.elem);
        this.codeKeys = new FlyPatchCodeKeys(this.textarea, () => this.autocomplete.isOpen());
        this.view = new FlyPatchWorkflowView(q('.flypatch-wf-scroll'), () => this.nodeClasses);
        this.snippets = new FlyPatchSnippets(this);
        this.menu = new FlyPatchMenu(this.modal);
        this.picker = new FlyPatchNodePicker(this.modal, this.snippets);
        this.view.onWrench = (target, button) => {
            this.picker.close();
            this.menu.show(button, this.snippets.actionsFor(target), code => this.insertSnippet(code));
        };
        q('.flypatch-add-node-button').addEventListener('click', e => {
            this.menu.close();
            if (this.picker.isOpen()) {
                this.picker.close();
                return;
            }
            if (!this.hasNodeInfo()) {
                this.loadNodeInfo(() => {
                    if (this.picker.isOpen()) {
                        this.picker.update();
                    }
                });
            }
            this.picker.show(e.currentTarget, code => this.insertSnippet(code));
        });
        this.diffDialog = new FlyPatchDiffDialog(this);
        q('.flypatch-diff-button').addEventListener('click', () => {
            this.menu.close();
            this.picker.close();
            this.diffDialog.open();
        });
        q('.flypatch-comfy-button').addEventListener('click', () => this.sendToComfy());
        /** True once the user has placed the caret in the editor (otherwise snippets go at the end). */
        this.caretKnown = false;
        for (let eventName of ['mouseup', 'keyup']) {
            this.textarea.addEventListener(eventName, () => {
                this.caretKnown = true;
            });
        }
        /** Element showing what the cursor's line works on. */
        this.lineInfo = q('.flypatch-line-info');
        this.lineInfo.addEventListener('click', () => this.view.scrollToLineHighlight());
        for (let eventName of ['mouseup', 'keyup', 'input', 'focus']) {
            this.textarea.addEventListener(eventName, () => this.scheduleLineHighlight());
        }
        document.addEventListener('selectionchange', () => {
            if (document.activeElement == this.textarea) {
                this.scheduleLineHighlight();
            }
        });
        this.textarea.addEventListener('scroll', () => {
            this.gutterInner.style.transform = `translateY(${-this.textarea.scrollTop}px)`;
        });
        this.textarea.addEventListener('keydown', e => this.onEditorKey(e));
        this.textarea.addEventListener('mousemove', e => this.onEditorHover(e));
        this.textarea.addEventListener('mouseleave', () => this.view.setHoverHighlight(null));
        this.textarea.addEventListener('input', () => this.view.setHoverHighlight(null));
        this.fileSelect.addEventListener('change', () => this.onFileSelected());
        q('.flypatch-save-button').addEventListener('click', () => this.save(false));
        q('.flypatch-saveas-button').addEventListener('click', () => this.save(true));
        q('.flypatch-delete-button').addEventListener('click', () => this.deleteFile());
        q('.flypatch-apply-button').addEventListener('click', () => this.apply());
        q('.flypatch-close-button').addEventListener('click', () => this.close());
        q('.flypatch-refresh-button').addEventListener('click', () => this.runPreview());
        q('.flypatch-wf-filter').addEventListener('input', e => this.view.setFilter(e.target.value));
        this.patchedCheck = q('.flypatch-patched-check');
        this.patchedCheck.addEventListener('change', () => {
            this.view.setMode(this.patchedCheck.checked ? 'patched' : 'original');
            this.updateStats();
        });
        this.messages.addEventListener('click', e => {
            let item = e.target.closest('[data-line]');
            if (item && parseInt(item.dataset.line) > 0) {
                this.goToLine(parseInt(item.dataset.line));
            }
        });
    }

    /**
     * Opens the editor for one of the FlyPatch group's scripts.
     * @param target {text, name, settings, savedText, apply(text, name)}: the script's text, the saved script it came from ('' if none), its
     * settings (the preview uses them), that file's text (to tell whether it's been changed), and what 'Apply & Close' calls with the edited
     * text and the saved script it now matches.
     */
    open(target) {
        if (!this.modal) {
            this.build();
        }
        this.target = target;
        this.lastGoodPreview = null;
        this.previewIsStale = false;
        let kept = this.kept;
        this.kept = null;
        if (kept && kept.targetText == target.text) {
            // Back from 'To ComfyUI': continue where the editor was.
            this.setText(kept.text);
            this.currentFile = kept.file;
            this.fileText = kept.fileText;
        }
        else {
            this.setText(target.text);
            this.currentFile = target.name || '';
            // Compared with the editor text, which has tabs for indentation: a saved script indented with spaces isn't 'changed' just by opening it.
            this.fileText = target.name ? FlyPatchCodeKeys.tabsForSpaces(target.savedText != null ? target.savedText : target.text) : '';
        }
        this.refreshFileList();
        if (!this.hasNodeInfo()) {
            this.loadNodeInfo();
        }
        $(this.modal).modal('show');
        setTimeout(() => {
            this.highlight.syncStyle();
            this.textarea.focus();
            if (this.diffDialog.awaitingReturn) {
                // Back from sending Swarm's workflow to ComfyUI for a diff: continue with importing it.
                this.diffDialog.open();
            }
        }, 200);
        this.runPreview();
    }

    /**
     * Inserts a code snippet as new line(s) at the cursor: after the cursor's line (or replacing it, if it's blank), matching its indentation
     * (one level deeper after a line ending in ':'). Without a known cursor position, it goes at the end of the script.
     */
    insertSnippet(code) {
        if (this.snippetOpensBlock(code)) {
            this.insertTopLevelSnippet(code);
            return;
        }
        let ta = this.textarea;
        let value = ta.value;
        let pos = this.caretKnown ? ta.selectionEnd : value.length;
        let lineStart = value.lastIndexOf('\n', pos - 1) + 1;
        let lineEnd = value.indexOf('\n', pos);
        if (lineEnd < 0) {
            lineEnd = value.length;
        }
        let line = value.substring(lineStart, lineEnd);
        let indent = line.match(/^[ \t]*/)[0];
        if (line.replace(/#.*$/, '').trimEnd().endsWith(':')) {
            indent += this.codeKeys.indent;
        }
        let body = code.split('\n').map(l => l.length > 0 ? indent + l : l).join('\n');
        let insertAt;
        let text;
        if (line.trim().length == 0) {
            ta.focus();
            ta.setSelectionRange(lineStart, lineEnd);
            insertAt = lineStart;
            text = body;
        }
        else {
            ta.focus();
            ta.setSelectionRange(lineEnd, lineEnd);
            insertAt = lineEnd;
            text = '\n' + body;
        }
        this.codeKeys.insertText(text);
        let end = insertAt + text.length;
        ta.setSelectionRange(end, end);
        this.caretKnown = true;
        this.scrollToOffset(insertAt + (text.startsWith('\n') ? 1 : 0));
    }

    /** True if a snippet opens an indented block (eg 'splice after X:'), which then gets inserted at the top level. */
    snippetOpensBlock(code) {
        return code.split('\n').some(line => line.replace(/#.*$/, '').trimEnd().endsWith(':'));
    }

    /**
     * Inserts a block snippet at the top level, unindented, after the end of the top-level statement the cursor is in (so it never splits an
     * existing block), separated by a blank line. On a blank top-level line it simply goes there. Without a known cursor it goes at the end.
     */
    insertTopLevelSnippet(code) {
        let ta = this.textarea;
        let value = ta.value;
        let lines = value.split('\n');
        let isBlank = line => line.trim().length == 0 || line.trim().startsWith('#');
        let startsStatement = line => !isBlank(line) && !/^[ \t]/.test(line) && !/^[}\])]/.test(line);
        let cursorLine = this.caretKnown ? value.substring(0, ta.selectionEnd).split('\n').length - 1 : lines.length - 1;
        let lastLine = cursorLine;
        for (let i = cursorLine + 1; i < lines.length && !startsStatement(lines[i]); i++) {
            lastLine = i;
        }
        while (lastLine > cursorLine && lines[lastLine].trim().length == 0) {
            lastLine--;
        }
        let lineStart = lines.slice(0, lastLine).reduce((sum, l) => sum + l.length + 1, 0);
        let lineEnd = lineStart + lines[lastLine].length;
        let nextIsCode = lastLine + 1 < lines.length && lines[lastLine + 1].trim().length > 0;
        let text;
        let codeStart;
        ta.focus();
        if (lines[lastLine].trim().length == 0) {
            let previousIsCode = lastLine > 0 && lines[lastLine - 1].trim().length > 0;
            ta.setSelectionRange(lineStart, lineEnd);
            text = (previousIsCode ? '\n' : '') + code + (nextIsCode ? '\n' : '');
            codeStart = lineStart + (previousIsCode ? 1 : 0);
        }
        else {
            ta.setSelectionRange(lineEnd, lineEnd);
            text = '\n\n' + code + (nextIsCode ? '\n' : '');
            codeStart = lineEnd + 2;
        }
        this.codeKeys.insertText(text);
        let caret = codeStart + code.length;
        ta.setSelectionRange(caret, caret);
        this.caretKnown = true;
        this.scrollToOffset(codeStart);
    }

    /** Scrolls the editor so the line at the given text offset is comfortably in view. */
    scrollToOffset(offset) {
        let ta = this.textarea;
        let lineNumber = ta.value.substring(0, offset).split('\n').length;
        let lineHeight = parseFloat(window.getComputedStyle(ta).lineHeight) || 19;
        let wantedTop = (lineNumber - 1) * lineHeight;
        if (wantedTop < ta.scrollTop || wantedTop > ta.scrollTop + ta.clientHeight - lineHeight * 3) {
            ta.scrollTop = Math.max(0, wantedTop - ta.clientHeight / 3);
        }
    }

    /** Updates the cursor-line highlight on the next animation frame (coalesces bursts of caret events). */
    scheduleLineHighlight() {
        if (this.lineHighlightPending) {
            return;
        }
        this.lineHighlightPending = true;
        requestAnimationFrame(() => {
            this.lineHighlightPending = false;
            this.updateLineHighlight();
        });
    }

    /**
     * The script lines the cursor is "on": its own line, plus the start of a multi-line statement it's inside (eg a node literal spread over lines),
     * plus every line of the block if the line opens one (ends with ':').
     */
    cursorLines() {
        let ta = this.textarea;
        let text = ta.value;
        let pos = ta.selectionStart;
        let lines = text.split('\n');
        let cursorLine = text.substring(0, pos).split('\n').length;
        let result = new Set([cursorLine]);
        let depth = 0;
        let openStart = -1;
        for (let token of flyPatchSyntax.tokenize(text.substring(0, pos))) {
            if (token.type == 'punct' && (token.text == '{' || token.text == '(' || token.text == '[')) {
                if (depth == 0) {
                    openStart = token.start;
                }
                depth++;
            }
            else if (token.type == 'punct' && (token.text == '}' || token.text == ')' || token.text == ']')) {
                depth = Math.max(0, depth - 1);
            }
        }
        if (depth > 0 && openStart >= 0) {
            let startLine = text.substring(0, openStart).split('\n').length;
            for (let i = startLine; i < cursorLine; i++) {
                result.add(i);
            }
        }
        let line = lines[cursorLine - 1] || '';
        if (line.replace(/#.*$/, '').trimEnd().endsWith(':')) {
            let indent = line.match(/^[ \t]*/)[0].length;
            for (let i = cursorLine; i < lines.length; i++) {
                let next = lines[i];
                if (next.trim().length == 0 || next.trim().startsWith('#')) {
                    continue;
                }
                if (next.match(/^[ \t]*/)[0].length <= indent) {
                    break;
                }
                result.add(i + 1);
            }
        }
        return result;
    }

    /** Highlights, in the workflow view, the nodes that the cursor's line creates/changes/removes (strong) or reads (light). */
    updateLineHighlight() {
        if (!this.view || !this.lineInfo) {
            return;
        }
        let data = this.view.data;
        if (!data || !data.line_nodes || this.previewIsStale) {
            this.view.setLineHighlight(null);
            this.lineInfo.textContent = this.previewIsStale ? 'cursor line: (preview is out of date)' : '';
            return;
        }
        let affected = new Set();
        let referenced = new Set();
        for (let line of this.cursorLines()) {
            let entry = data.line_nodes[`${line}`];
            if (!entry) {
                continue;
            }
            for (let id of entry.affected) {
                affected.add(id);
            }
            for (let id of entry.referenced) {
                referenced.add(id);
            }
        }
        for (let id of affected) {
            referenced.delete(id);
        }
        this.view.setLineHighlight({ affected: affected, referenced: referenced });
        let parts = [];
        if (affected.size > 0) {
            parts.push(`${affected.size} changed`);
        }
        if (referenced.size > 0) {
            parts.push(`${referenced.size} read`);
        }
        this.lineInfo.textContent = parts.length > 0 ? `cursor line: ${parts.join(', ')}` : '';
    }

    /** Replaces the editor text, with any space indentation turned into tabs. */
    setText(text) {
        this.caretKnown = false;
        this.textarea.value = FlyPatchCodeKeys.tabsForSpaces(text);
        this.textarea.scrollTop = 0;
        this.textarea.scrollLeft = 0;
    }

    /** True while the editor is shown. */
    isOpen() {
        return !!this.modal && getComputedStyle(this.modal).display != 'none';
    }

    /** True if the editor text differs from the script it was opened for. */
    differsFromTarget() {
        return this.target && this.target.text != this.textarea.value;
    }

    /** Closes the editor, asking first if there are changes that weren't applied. */
    close() {
        if (this.differsFromTarget() && !confirm('Close without applying your changes to the FlyPatch scripts?')) {
            return;
        }
        this.autocomplete.close();
        $(this.modal).modal('hide');
    }

    /**
     * Loads a workflow for the current generate parameters into Swarm's Comfy Workflow tab and switches to it.
     * The editor closes without touching the parameter, and keeps its text for the next time it opens.
     * @param patched True for the patched workflow, false for Swarm's original, null for whichever the view shows.
     */
    sendToComfy(patched = null) {
        let tab = document.getElementById('maintab_comfyworkflow');
        if (!tab) {
            this.showStatus('The Comfy Workflow tab isn\'t available here.', true);
            return;
        }
        if (patched == null) {
            patched = this.view.mode == 'patched';
        }
        let input;
        try {
            // The editor's text as the only script, with its own settings (whether or not the group is on), or no script for Swarm's original.
            // No script names: a name without text would make the saved script of that name run.
            input = getGenInput({ flypatchscript: patched ? this.textarea.value : null, flypatchscriptname: null, flypatchsettings: patched && this.target ? this.target.settings || '' : null });
        }
        catch (e) {
            this.showStatus(`Couldn't read the generate parameters: ${e}`, true);
            return;
        }
        this.showStatus(`Building the ${patched ? 'patched' : 'original'} workflow...`, false);
        // Swarm's own route (the one behind the Comfy tab's import button), with the real input, images included.
        genericRequest('ComfyGetGeneratedWorkflow', input, data => {
            this.kept = { targetText: this.target ? this.target.text : '', text: this.textarea.value, file: this.currentFile, fileText: this.fileText };
            this.autocomplete.close();
            this.diffDialog.close();
            $(this.modal).modal('hide');
            tab.click();
            this.loadIntoComfy(JSON.parse(data.workflow), Date.now());
        }, 0, e => this.showStatus(`${e}`, true));
    }

    /** Waits for the Comfy Workflow tab's editor to be ready (it loads on first visit), then loads the API-format workflow into it. */
    loadIntoComfy(workflow, started) {
        let frame = document.getElementById('comfy_workflow_frame');
        let win = frame ? frame.contentWindow : null;
        if (!win || !win.app || !win.app.graph || !win.LiteGraph) {
            if (Date.now() - started > 60000) {
                showError('The Comfy Workflow tab didn\'t finish loading, so the workflow couldn\'t be put there.');
                return;
            }
            setTimeout(() => this.loadIntoComfy(workflow, started), 250);
            return;
        }
        // Like Swarm's own import: the clone works around litegraph's prototype handling.
        win.app.loadApiJson(win.LiteGraph.cloneObject(workflow));
    }

    /** Puts the editor text into the script it was opened for (now matching the saved script loaded or saved here, if any) and closes. */
    apply() {
        if (this.target) {
            this.target.apply(this.textarea.value, this.currentFile);
        }
        this.autocomplete.close();
        $(this.modal).modal('hide');
    }

    /** Called after every highlight update (any text change). */
    onTextChanged() {
        this.updateGutter();
        this.updateFileStatus();
        if (this.liveCheck && this.liveCheck.checked) {
            clearTimeout(this.previewTimer);
            this.previewTimer = setTimeout(() => this.runPreview(false), 900);
        }
    }

    /**
     * The node classes in the previewed workflow, with how many nodes of each: {class: count}, or null before the first preview.
     * Swarm's original workflow counts, plus nodes the patch created (which the script can also find).
     */
    workflowClasses() {
        let data = this.view ? this.view.data : null;
        if (!data || (!data.original && !data.patched)) {
            return null;
        }
        let counts = {};
        for (let workflow of [data.original, data.patched]) {
            let seen = {};
            for (let node of Object.values(workflow || {})) {
                seen[node.class_type] = (seen[node.class_type] || 0) + 1;
            }
            for (let name of Object.keys(seen)) {
                counts[name] = Math.max(counts[name] || 0, seen[name]);
            }
        }
        return counts;
    }

    /** Highlights the nodes the selector or name under the mouse stands for, using the spans from the latest preview of this exact text. */
    onEditorHover(e) {
        let data = this.view.data;
        let spans = data && data.spans && this.previewText == this.textarea.value ? data.spans : null;
        let pos = spans ? this.textPositionAt(e) : null;
        let best = null;
        if (pos) {
            for (let key of Object.keys(spans)) {
                let [line, col] = key.split(':').map(n => parseInt(n));
                let [endCol, ids] = spans[key];
                if (line == pos.line && pos.col >= col && pos.col < endCol && ids.length > 0 && (!best || endCol - col < best.width)) {
                    best = { width: endCol - col, ids: ids };
                }
            }
        }
        let key = best ? best.ids.join(',') : '';
        if (key != this.hoverKey) {
            this.hoverKey = key;
            this.view.setHoverHighlight(best ? new Set(best.ids) : null);
        }
    }

    /** The 1-based line and column of the character under the mouse in the editor, or null. Relies on the editor's monospace font. */
    textPositionAt(e) {
        let ta = this.textarea;
        let style = getComputedStyle(ta);
        let rect = ta.getBoundingClientRect();
        let x = e.clientX - rect.left - parseFloat(style.borderLeftWidth) - parseFloat(style.paddingLeft) + ta.scrollLeft;
        let y = e.clientY - rect.top - parseFloat(style.borderTopWidth) - parseFloat(style.paddingTop) + ta.scrollTop;
        let lineHeight = parseFloat(style.lineHeight);
        if (isNaN(lineHeight)) {
            lineHeight = parseFloat(style.fontSize) * 1.2;
        }
        if (x < 0 || y < 0) {
            return null;
        }
        let lines = ta.value.split('\n');
        let lineIndex = Math.floor(y / lineHeight);
        if (lineIndex >= lines.length) {
            return null;
        }
        if (!this.measureContext) {
            this.measureContext = document.createElement('canvas').getContext('2d');
        }
        this.measureContext.font = `${style.fontStyle} ${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
        let charWidth = this.measureContext.measureText('0123456789').width / 10;
        let tabSize = parseInt(style.tabSize) || 8;
        let text = lines[lineIndex];
        let visual = 0;
        for (let i = 0; i < text.length; i++) {
            let width = text[i] == '\t' ? tabSize - (visual % tabSize) : 1;
            if (x < (visual + width) * charWidth) {
                return { line: lineIndex + 1, col: i + 1 };
            }
            visual += width;
        }
        return null;
    }

    /** Editor-level shortcuts. */
    onEditorKey(e) {
        if (e.key == 's' && (e.ctrlKey || e.metaKey)) {
            e.preventDefault();
            this.save(false);
        }
        else if (e.key == 'Enter' && (e.ctrlKey || e.metaKey)) {
            e.preventDefault();
            this.runPreview();
        }
    }

    /** Redraws the line number gutter. */
    updateGutter() {
        if (!this.gutterInner) {
            return;
        }
        let count = this.textarea.value.split('\n').length;
        let html = '';
        for (let i = 1; i <= count; i++) {
            html += `<div class="${i == this.errorLine ? 'flypatch-gutter-error' : ''}">${i}</div>`;
        }
        this.gutterInner.innerHTML = html;
        this.gutterInner.style.transform = `translateY(${-this.textarea.scrollTop}px)`;
    }

    /** Selects the given line in the editor. */
    goToLine(line) {
        let lines = this.textarea.value.split('\n');
        let start = 0;
        for (let i = 0; i < line - 1 && i < lines.length; i++) {
            start += lines[i].length + 1;
        }
        let end = start + (lines[line - 1] || '').length;
        this.textarea.focus();
        this.textarea.setSelectionRange(start, end);
        let lineHeight = parseFloat(window.getComputedStyle(this.textarea).lineHeight) || 18;
        this.textarea.scrollTop = Math.max(0, (line - 4) * lineHeight);
    }

    /** True if node info has been loaded and isn't empty (it's empty while ComfyUI is still starting). */
    hasNodeInfo() {
        return this.nodeClasses != null && Object.keys(this.nodeClasses).length > 0;
    }

    /** Loads node info for autocomplete, output names and the node picker. Safe to call again; an empty result (backend still starting) is retried next time. */
    loadNodeInfo(then = null) {
        if (this.nodeInfoPending) {
            if (then) {
                this.nodeInfoCallbacks.push(then);
            }
            return;
        }
        this.nodeInfoPending = true;
        this.nodeInfoCallbacks = then ? [then] : [];
        let finish = () => {
            this.nodeInfoPending = false;
            for (let callback of this.nodeInfoCallbacks) {
                callback();
            }
            this.nodeInfoCallbacks = [];
        };
        genericRequest('FlyPatchNodeInfo', {}, data => {
            this.nodeClasses = data.classes;
            this.view.render();
            this.highlight.update();
            finish();
        }, 0, e => {
            console.log(`FlyPatch: couldn't load node info: ${e}`);
            finish();
        });
    }

    /** Reloads the saved-script dropdown, keeping (or setting) the current selection. */
    refreshFileList(then = null) {
        genericRequest('FlyPatchListScripts', {}, data => {
            let html = `<option value="">(New script)</option>`;
            for (let name of data.scripts) {
                html += `<option value="${escapeHtmlNoBr(name)}">${escapeHtmlNoBr(name)}</option>`;
            }
            this.fileSelect.innerHTML = html;
            if (!data.scripts.includes(this.currentFile)) {
                this.currentFile = '';
            }
            this.fileSelect.value = this.currentFile;
            this.updateFileStatus();
            if (then) {
                then();
            }
        });
    }

    /** Shows/hides the name box and the unsaved marker. */
    updateFileStatus() {
        if (!this.fileSelect) {
            return;
        }
        let isNew = this.currentFile == '';
        this.nameInput.style.display = isNew ? '' : 'none';
        this.modal.querySelector('.flypatch-delete-button').style.display = isNew ? 'none' : '';
        this.modal.querySelector('.flypatch-saveas-button').style.display = isNew ? 'none' : '';
        let dirty = this.textarea.value != this.fileText;
        this.fileStatus.textContent = isNew ? (this.textarea.value.length > 0 ? 'not saved' : '') : (dirty ? 'unsaved changes' : 'saved');
        this.fileStatus.classList.toggle('flypatch-dirty', dirty && this.textarea.value.length > 0);
    }

    /** Loads the script picked in the dropdown. */
    onFileSelected() {
        let name = this.fileSelect.value;
        if (this.textarea.value != this.fileText && this.textarea.value.length > 0 && !confirm('Discard unsaved changes in the editor?')) {
            this.fileSelect.value = this.currentFile;
            return;
        }
        if (name == '') {
            this.currentFile = '';
            this.fileText = '';
            this.nameInput.value = '';
            this.setText('');
            this.updateFileStatus();
            return;
        }
        genericRequest('FlyPatchLoadScript', { name: name }, data => {
            this.currentFile = data.name;
            this.fileText = FlyPatchCodeKeys.tabsForSpaces(data.script);
            this.setText(data.script);
            this.updateFileStatus();
            this.runPreview();
        });
    }

    /** Saves the script. New scripts (or 'Save As') use the name box. */
    save(asNew) {
        let isNew = asNew || this.currentFile == '';
        let name = this.currentFile;
        if (isNew) {
            if (asNew && this.currentFile != '') {
                name = prompt('Save as a new script named:', `${this.currentFile} copy`);
                if (!name) {
                    return;
                }
            }
            else {
                name = this.nameInput.value.trim();
                if (!name) {
                    this.nameInput.focus();
                    this.showStatus('Type a name for the new script first.', true);
                    return;
                }
            }
        }
        let text = this.textarea.value;
        let doSave = overwrite => {
            genericRequest('FlyPatchSaveScript', { name: name, script: text, overwrite: overwrite }, data => {
                this.currentFile = data.name;
                this.fileText = text;
                this.refreshFileList();
                this.showStatus(`Saved '${data.name}'.`, false);
                flyPatchHelper.onScriptSaved(data.name, text);
            }, 0, e => {
                if (!overwrite && `${e}`.includes('already exists') && confirm(`A script named '${name}' already exists. Overwrite it?`)) {
                    doSave(true);
                    return;
                }
                this.showStatus(`${e}`, true);
            });
        };
        doSave(!isNew);
    }

    /** Deletes the current saved script, after confirmation. */
    deleteFile() {
        if (!this.currentFile || !confirm(`Delete the saved script '${this.currentFile}' from disk? This can't be undone.`)) {
            return;
        }
        genericRequest('FlyPatchDeleteScript', { name: this.currentFile }, () => {
            this.showStatus(`Deleted '${this.currentFile}'.`, false);
            flyPatchHelper.onScriptSaved(this.currentFile, false);
            this.currentFile = '';
            this.fileText = '';
            this.refreshFileList();
        });
    }

    /** A small white PNG as a data URL, made once, to stand in for big images in preview requests. */
    getPlaceholderImage() {
        if (!this.placeholderImage) {
            let canvas = document.createElement('canvas');
            canvas.width = 64;
            canvas.height = 64;
            let ctx = canvas.getContext('2d');
            ctx.fillStyle = '#ffffff';
            ctx.fillRect(0, 0, canvas.width, canvas.height);
            this.placeholderImage = canvas.toDataURL('image/png');
        }
        return this.placeholderImage;
    }

    /**
     * Prepares the generate input for a live preview: big embedded images (init image, mask, prompt images) become a small placeholder image,
     * so the workflow keeps its shape without uploading them on every keystroke, and other big embedded data (eg video, audio) is left out.
     * Previews never show those values anyway (the server shortens them in what it sends back).
     */
    previewInput(input) {
        let minLength = 4096;
        let swap = value => {
            if (typeof value != 'string' || value.length < minLength || !value.startsWith('data:')) {
                return value;
            }
            return value.startsWith('data:image/') ? this.getPlaceholderImage() : null;
        };
        let result = {};
        for (let key of Object.keys(input)) {
            let value = input[key];
            if (Array.isArray(value)) {
                let items = [];
                for (let item of value) {
                    let swapped = swap(item);
                    if (swapped != null) {
                        items.push(swapped);
                    }
                }
                result[key] = items;
            }
            else {
                let swapped = swap(value);
                if (swapped != null) {
                    result[key] = swapped;
                }
            }
        }
        return result;
    }

    /** Shows a short status message in the top bar. */
    showStatus(text, isError) {
        this.fileStatus.textContent = text;
        this.fileStatus.classList.toggle('flypatch-dirty', isError);
        clearTimeout(this.statusTimer);
        this.statusTimer = setTimeout(() => this.updateFileStatus(), 4000);
    }

    /** Updates the node count / diff summary. */
    updateStats() {
        let stats = this.view.stats();
        if (!stats) {
            this.statsElem.textContent = '';
            return;
        }
        let text = `${stats.nodes} nodes`;
        if (this.view.mode == 'patched') {
            text += ` · ${stats.created} new · ${stats.changed} changed · ${stats.rewired} rewired · ${stats.removed} removed`;
        }
        this.statsElem.textContent = text;
    }

    /**
     * Asks the server for the original and patched workflows for the current generate-tab parameters.
     * @param manual True for explicit refreshes (button, Ctrl+Enter, opening, loading). Automatic (live) refreshes keep showing the last working preview while the script has an error, since it's usually just half-typed.
     */
    runPreview(manual = true) {
        clearTimeout(this.previewTimer);
        let input;
        try {
            // With the edited script's own settings (the parameter holds every script's, entry by entry).
            input = getGenInput({ flypatchsettings: this.target ? this.target.settings || '' : null });
        }
        catch (e) {
            this.renderMessages({ patch_error: `Couldn't read the generate parameters: ${e}` });
            return;
        }
        let seq = ++this.previewSeq;
        this.statsElem.textContent = 'generating preview...';
        let script = this.textarea.value;
        genericRequest('FlyPatchPreview', { input: this.previewInput(input), script: script }, data => {
            if (seq != this.previewSeq) {
                return;
            }
            if (data.no_backend) {
                // No ComfyUI backend yet: say so, and ask again shortly while the editor is open.
                this.previewText = null;
                this.view.setData(data);
                this.renderMessages({});
                this.statsElem.textContent = 'waiting for ComfyUI...';
                clearTimeout(this.backendRetryTimer);
                this.backendRetryTimer = setTimeout(() => {
                    if (this.isOpen()) {
                        this.runPreview(false);
                    }
                }, 5000);
                return;
            }
            if (!this.hasNodeInfo()) {
                // Eg ComfyUI only just started: now its node info (for autocomplete and checks) can load too.
                this.loadNodeInfo();
            }
            let keepOld = !manual && data.patch_error && this.lastGoodPreview;
            if (keepOld) {
                this.previewIsStale = true;
            }
            else {
                this.previewIsStale = !!data.patch_error;
                this.previewText = script;
                this.view.setData(data);
                if (!data.patch_error) {
                    this.lastGoodPreview = data;
                }
            }
            this.renderMessages(data, keepOld);
            this.updateStats();
            this.updateLineHighlight();
        }, 0, e => {
            if (seq != this.previewSeq) {
                return;
            }
            let keepOld = !manual && this.lastGoodPreview;
            if (!keepOld) {
                this.previewText = null;
                this.view.setData(null);
            }
            this.previewIsStale = true;
            this.renderMessages({ patch_error: `${e}` }, keepOld);
            this.updateStats();
            this.updateLineHighlight();
        });
    }

    /**
     * Shows the patch error, warnings, logs and dumps below the editor.
     * @param data The preview response.
     * @param keptOld True if the workflow view still shows the last working preview instead of this one.
     */
    renderMessages(data, keptOld = false) {
        let html = '';
        this.errorLine = data.error_line || 0;
        if (data.patch_error) {
            let note = keptOld ? '\n<i>The workflow view still shows the last working version (press Refresh to see this one).</i>' : (data.partial ? '\n<i>The Patched view shows the workflow as it was when the error happened.</i>' : '');
            html += `<div class="flypatch-msg flypatch-msg-error" data-line="${this.errorLine}">${escapeHtmlNoBr(data.patch_error)}${note}</div>`;
        }
        if (data.original_error) {
            html += `<div class="flypatch-msg flypatch-msg-error">Swarm couldn't build the workflow for the current parameters: ${escapeHtmlNoBr(data.original_error)}</div>`;
        }
        let missingHtml = flyPatchHelper.missingHtml(data.missing_nodes, data.missing_models, data.node_folder);
        if (missingHtml) {
            html += `<div class="flypatch-msg flypatch-msg-warning">${missingHtml}</div>`;
        }
        for (let msg of data.messages || []) {
            let line = msg.line ? `<span class="flypatch-msg-line">line ${msg.line}</span>` : '';
            if (msg.kind == 'dump') {
                html += `<details class="flypatch-msg flypatch-msg-dump" data-line="${msg.line}"><summary>${line} log (nodes)</summary><pre>${escapeHtmlNoBr(msg.text)}</pre></details>`;
            }
            else {
                html += `<div class="flypatch-msg flypatch-msg-${msg.kind}" data-line="${msg.line}">${line} ${escapeHtmlNoBr(msg.text)}</div>`;
            }
        }
        if (html == '' && data.patched) {
            html = `<div class="flypatch-msg flypatch-msg-ok">Patch OK.</div>`;
        }
        this.messages.innerHTML = html;
        // After an install (once ComfyUI is back) or a model download, preview again.
        flyPatchHelper.bindInstallButtons(this.messages, () => this.runPreview());
        this.updateGutter();
    }
}

flyPatchEditor = new FlyPatchEditor();

/**
 * The FlyPatch group on the generate tab: a dropdown to pick a saved script and an Edit button, then a short summary of the script and its
 * settings ('param' controls). The script itself goes into the FlyPatch Script parameter (so presets and image metadata carry all of it, and it
 * runs on any server), and its saved name into FlyPatch Script Name, which is only informational: a name that isn't saved on this server just
 * leaves the script as one of its own.
 */
class FlyPatchHelper {
    /** Dropdown value of the entry for the script as it is in the parameters ('Custom script' or 'Edited: name'). Saved script names can't contain dots, so it never matches one. */
    static customValue = '.custom';

    constructor() {
        /**
         * The scripts, in the order they run: [{name, text, settings}]. name is the saved script it came from ('' for a script of its own), settings
         * its settings text ('name=value, ...'). There's always at least one (maybe empty, for 'None'). The parameters hold them entry by entry (FlyPatchList).
         */
        this.entries = [this.emptyEntry()];
        /** Results of the requirements check (missing nodes and models, wrong kind of model), by selected model and script text. */
        this.requirements = {};
        /** The last known choices of 'param ... in Node.input' settings by script text (see requirementsFor). */
        this.knownChoices = {};
        /** Saved script names, or null until listed. */
        this.savedNames = null;
        /** Saved scripts' texts by name (null while loading, false if missing). */
        this.savedTexts = {};
        /** The parameter values the group last wrote (to tell its own changes from presets and reused parameters). */
        this.written = null;
        /** The FlyPatch Prompt Scripts value the group last drew. */
        this.shownPromptScripts = null;
        /** True while a read of the parameters is scheduled (see scheduleRead). */
        this.readPending = false;
        /** True once the preset dialog's open event is hooked (see hookPresetDialog). */
        this.presetDialogHooked = false;
        postParamBuildSteps.push(() => this.attach());
        // Swarm's refresh also reloads ComfyUI's lists, so check again what scripts need and what their dropdowns offer.
        refreshParamsExtra.push(() => {
            this.requirements = {};
            this.render();
        });
        // Resetting parameters (also done when reusing an image's parameters) sets values in toggled groups without change events, which
        // would leave the group showing a script the parameter no longer has. Swarm runs these callbacks after every reset and reuse.
        hideParamCallbacks.push(() => this.syncFromParams());
        this.patchMetadataDisplay();
        this.hookPresetDialog();
        promptTabComplete.registerPrefix('flypatch', 'Run a saved FlyPatch script on this generation', prefix => {
            return promptTabComplete.getOrderedMatches(this.savedNames || [], prefix.toLowerCase());
        });
        promptTabComplete.registerPrefix('flypatch[setting=value]', 'Run a saved FlyPatch script with some of its settings changed', prefix => {
            return ['\nUse like "<flypatch[amount=0.8, method=lanczos]:sharpen>" to run the saved script "sharpen" with those values for its \'param\' settings.', '\nThe scripts a prompt ran are kept in the image\'s parameters, so reusing them runs the same scripts on any server.'];
        });
    }

    /** Hides Swarm's own fields for the two parameters (they keep the values) and shows the dropdown instead. */
    attach() {
        // In case the preset dialog wasn't on the page yet when FlyPatch loaded.
        this.hookPresetDialog();
        let scriptInput = document.getElementById('input_flypatchscript');
        if (!scriptInput || scriptInput.dataset.flypatchAttached) {
            return;
        }
        scriptInput.dataset.flypatchAttached = 'true';
        this.scriptInput = scriptInput;
        this.nameInput = document.getElementById('input_flypatchscriptname');
        let scriptBox = scriptInput.closest('.auto-input') || scriptInput;
        this.root = createDiv(null, 'flypatch-group');
        scriptBox.before(this.root);
        // A class rather than an inline style: Swarm sets parameter boxes' display itself (eg for feature checks), which would show them again.
        scriptBox.classList.add('flypatch-hidden-param');
        this.promptScriptsInput = document.getElementById('input_flypatchpromptscripts');
        this.settingsInput = document.getElementById('input_flypatchsettings');
        for (let input of [this.nameInput, this.promptScriptsInput, this.settingsInput]) {
            let box = input ? (input.closest('.auto-input') || input) : null;
            if (box) {
                box.classList.add('flypatch-hidden-param');
            }
        }
        if (this.promptScriptsInput) {
            for (let eventName of ['input', 'change']) {
                this.promptScriptsInput.addEventListener(eventName, () => {
                    this.remember();
                    this.render();
                });
            }
        }
        for (let input of [scriptInput, this.nameInput, this.settingsInput]) {
            for (let eventName of ['input', 'change']) {
                if (input) {
                    input.addEventListener(eventName, () => this.scheduleRead());
                }
            }
        }
        // Another model may not be one the scripts are for ('require model_class'): check again.
        let modelInput = document.getElementById('input_model');
        if (modelInput) {
            modelInput.addEventListener('change', () => {
                if (this.hasScript()) {
                    this.render();
                }
            });
        }
        this.restoreRemembered();
        this.readParam();
        this.refreshSaved();
    }

    /**
     * Reads the parameters back once the current batch of changes is done. Presets, and other extensions sending settings to the Generate tab,
     * set one parameter after another, each with its own change event: read one at a time, a script followed by its name would look like a
     * name-only preset and load the saved script over the text that came with it.
     */
    scheduleRead() {
        if (this.readPending) {
            return;
        }
        this.readPending = true;
        setTimeout(() => {
            this.readPending = false;
            if (this.paramState() != this.written) {
                this.readParam();
            }
            this.groupOffWithoutScript();
        }, 0);
    }

    /**
     * Turns the FlyPatch group off when it has nothing to run (no script, no name, no prompt scripts). Swarm turns a group on whenever one of
     * its parameters changes, which includes choosing 'None' and settings sent with empty FlyPatch values, but an empty FlyPatch group does nothing.
     */
    groupOffWithoutScript() {
        let groupToggle = document.getElementById('input_group_content_flypatch_toggle');
        // Empty when every entry is (rows set to 'None' are empty entries).
        let empty = input => !input || FlyPatchList.split(input.value).every(part => part.trim().length == 0);
        if (!groupToggle || !groupToggle.checked || !empty(this.scriptInput) || !empty(this.nameInput) || !empty(this.promptScriptsInput)) {
            return;
        }
        groupToggle.checked = false;
        triggerChangeFor(groupToggle);
    }

    /** The script, name and settings parameters' current values, as one comparable string. */
    paramState() {
        return `${this.nameInput ? this.nameInput.value : ''}\n${this.settingsInput ? this.settingsInput.value : ''}\n${this.scriptInput.value}`;
    }

    /** A script entry for 'None' (or a row just added). */
    emptyEntry() {
        return { name: '', text: '', settings: '' };
    }

    /** True if any of the scripts has text. */
    hasScript() {
        return this.entries.some(e => e.text.trim().length > 0);
    }

    /** The settings of script i ({name: text}). */
    currentSettings(i) {
        return FlyPatchParamControls.parseSettings(this.entries[i] ? this.entries[i].settings : '');
    }

    /** Sets one setting of script i from a control: a value equal to the script's default is left out, so the parameter holds only what was changed. */
    setSetting(i, param, value) {
        let settings = this.currentSettings(i);
        if (value == param.value) {
            delete settings[param.name];
        }
        else {
            settings[param.name] = FlyPatchParamControls.settingText(param, value);
        }
        this.entries[i].settings = FlyPatchParamControls.formatSettings(settings);
        this.write();
    }

    /** A settings text, keeping only the settings the script text has a 'param' for (eg after switching to an edited script). */
    settingsFor(settingsText, scriptText) {
        let names = FlyPatchParamControls.paramsOf(scriptText).map(p => p.name);
        let settings = FlyPatchParamControls.parseSettings(settingsText);
        for (let name of Object.keys(settings)) {
            if (!names.includes(name)) {
                delete settings[name];
            }
        }
        return FlyPatchParamControls.formatSettings(settings);
    }

    /**
     * Fixes Swarm's new-preset dialog, which starts every text parameter as '{value} <current text>' (adding to the current text when the
     * preset applies). For the script, its name and the prompt scripts that would join two scripts, so a preset replaces those instead.
     * FlyPatch Settings keeps '{value}': a preset with eg '{value} upscale=2' changes only that setting.
     * Done when the dialog opens (Bootstrap's 'show.bs.modal'), after Swarm filled it in, rather than by replacing Swarm's clearPresetView, so
     * other extensions can do the same. Editing a preset (preset_to_edit set) keeps the preset's own values.
     */
    hookPresetDialog() {
        let modal = document.getElementById('add_preset_modal');
        if (!modal || this.presetDialogHooked) {
            return;
        }
        this.presetDialogHooked = true;
        modal.addEventListener('show.bs.modal', () => {
            if (typeof preset_to_edit != 'undefined' && preset_to_edit) {
                return;
            }
            for (let id of ['flypatchscript', 'flypatchscriptname', 'flypatchpromptscripts']) {
                let elem = document.getElementById(`input_${id}`);
                let presetElem = document.getElementById(`preset_input_${id}`);
                let toggle = document.getElementById(`preset_input_${id}_toggle`);
                if (!elem || !presetElem || !toggle) {
                    continue;
                }
                presetElem.value = elem.value;
                triggerChangeFor(presetElem);
                toggle.checked = false;
                doToggleEnable(presetElem.id);
            }
        });
    }

    /**
     * Wraps Swarm's metadata formatting so an image's info shows the FlyPatch scripts collapsed (a one-line summary that opens to the
     * highlighted code) rather than as their whole text, which can push the image out of view. The metadata itself is unchanged.
     * Swarm has no hook for how a value shows, so this wraps its function. The wrapper passes every argument on, changes only FlyPatch's own
     * entries, and leaves the result as Swarm made it if anything here fails, so other extensions wrapping the same function keep working.
     */
    patchMetadataDisplay() {
        if (typeof getFormattedMetadataEntries != 'function') {
            return;
        }
        let original = getFormattedMetadataEntries;
        getFormattedMetadataEntries = (...args) => {
            let result = original(...args);
            try {
                if (result && Array.isArray(result.entries)) {
                    let nameEntry = result.entries.find(e => e.id == 'flypatchscriptname');
                    let names = nameEntry ? FlyPatchList.split(`${nameEntry.compareValue}`) : [];
                    for (let entry of result.entries) {
                        if (entry.id == 'flypatchscript') {
                            // Several scripts show under their names; a single one as before (its first comment line as the summary).
                            // Rows set to 'None' are empty entries: left out, while the others keep their row numbers.
                            let texts = FlyPatchList.split(`${entry.compareValue}`);
                            let scripts = texts.map((text, i) => ({ name: texts.length > 1 ? (names[i] || `script ${i + 1}`) : null, text: text })).filter(s => s.text.trim().length > 0);
                            entry.valueHtml = this.collapsedScriptsHtml(entry, scripts);
                        }
                        else if ((entry.id == 'flypatchscriptname' || entry.id == 'flypatchsettings') && `${entry.compareValue}`.includes(FlyPatchList.separator)) {
                            // One entry per script: shown side by side instead of with the invisible separator.
                            entry.valueHtml = escapeHtmlNoBr(FlyPatchList.split(`${entry.compareValue}`).map(part => part.trim() || '–').join(' | '));
                        }
                        else if (entry.id == 'flypatchpromptscripts') {
                            let scripts = this.parseScriptMap(`${entry.compareValue}`);
                            if (scripts) {
                                entry.valueHtml = this.collapsedScriptsHtml(entry, scripts);
                            }
                        }
                    }
                }
            }
            catch (e) {
                console.log(`FlyPatch couldn't format its metadata entries: ${e}`);
            }
            return result;
        };
    }

    /** The scripts in a FlyPatch Prompt Scripts value ([{name, text}]), or null if it isn't a name-to-text JSON object. */
    parseScriptMap(json) {
        try {
            let map = JSON.parse(json);
            if (!map || typeof map != 'object' || Array.isArray(map)) {
                return null;
            }
            let scripts = [];
            for (let name of Object.keys(map)) {
                scripts.push({ name: name, text: `${map[name]}` });
            }
            return scripts;
        }
        catch (e) {
            return null;
        }
    }

    /** A metadata value showing scripts ([{name, text}]) as a summary (names, or a single script's first comment line, and line counts) that opens to their code. */
    collapsedScriptsHtml(entry, scripts) {
        let parts = [];
        let code = '';
        for (let script of scripts) {
            let lines = script.text.split('\n').filter(l => l.trim().length > 0).length;
            let label = script.name;
            if (!label) {
                let first = script.text.split('\n').find(l => l.trim().length > 0) || '';
                label = first.trim().startsWith('#') ? first.trim().replace(/^#+\s*/, '') : 'script';
            }
            parts.push(`${label} (${lines} line${lines == 1 ? '' : 's'})`);
            if (script.name) {
                code += `<span class="flypatch-meta-name"># ${escapeHtmlNoBr(script.name)}</span>\n`;
            }
            code += flyPatchSyntax.toHtml(script.text.replace(/\s+$/, '')) + '\n';
        }
        return `<details class="flypatch-meta-script"><summary class="param_view tag-text-soft tag-type-${entry.hash}" title="Click to show the script">${escapeHtmlNoBr(parts.join(', '))}</summary>`
            + `<pre class="flypatch-meta-code">${code.replace(/\n$/, '')}</pre></details>`;
    }

    /** Redraws from the parameters if they changed without the group noticing (no change events). */
    syncFromParams() {
        if (!this.scriptInput) {
            return;
        }
        if (this.paramState() != this.written) {
            this.readParam();
        }
        else if (this.promptScriptsInput && this.promptScriptsInput.value != this.shownPromptScripts) {
            this.remember();
            this.render();
        }
    }

    /**
     * Reads the scripts back from the parameters (eg after loading a preset or reusing an image's parameters), entry by entry. A name without
     * the script's text, or a new name with the text unchanged (a preset that only holds the name), loads that saved script.
     */
    readParam() {
        let previous = this.entries;
        this.written = this.paramState();
        this.remember();
        let texts = FlyPatchList.split(this.scriptInput.value);
        let names = FlyPatchList.split(this.nameInput ? this.nameInput.value : '');
        let settings = FlyPatchList.split(this.settingsInput ? this.settingsInput.value : '');
        let entries = [];
        let nameOnly = [];
        for (let i = 0; i < Math.max(texts.length, names.length, settings.length); i++) {
            let text = texts[i] || '';
            let name = (names[i] || '').trim();
            let before = previous[i] || this.emptyEntry();
            let onlyName = name.length > 0 && (text.trim().length == 0 || (text == before.text && name != before.name));
            let entry = { name: text.trim().length > 0 || onlyName ? name : '', text: text, settings: settings[i] || '' };
            if (onlyName) {
                nameOnly.push(entry);
            }
            else if (entry.name) {
                this.loadSaved(entry.name);
            }
            entries.push(entry);
        }
        this.entries = entries.length > 0 ? entries : [this.emptyEntry()];
        if (nameOnly.length > 0) {
            this.useSavedByName(nameOnly);
        }
        this.render();
    }

    /** Fills in the saved scripts of entries that only have a name, once all are loaded, unless the parameters changed again meanwhile. */
    useSavedByName(entries) {
        let state = this.written;
        let pending = entries.length;
        let loaded = new Map();
        for (let entry of entries) {
            delete this.savedTexts[entry.name];
            this.loadSaved(entry.name, text => {
                if (text != null) {
                    loaded.set(entry, text);
                }
                pending--;
                if (pending > 0 || this.paramState() != state) {
                    return;
                }
                for (let [named, savedText] of loaded) {
                    named.text = savedText;
                    named.settings = this.settingsFor(named.settings, savedText);
                }
                // Only fills in what the parameters named: whether FlyPatch is on stays as the preset, reload or reuse left it.
                this.write(false);
                this.render();
            });
        }
    }

    /** Lists the saved scripts again, then redraws. */
    refreshSaved() {
        genericRequest('FlyPatchListScripts', {}, data => {
            this.savedNames = data.scripts;
            this.render();
        });
    }

    /** Loads a saved script's text (once), then calls back with it (or null if there's no such script). */
    loadSaved(name, then = null) {
        let known = this.savedTexts[name];
        if (typeof known == 'string' || known === false) {
            // Strict: false means missing, unlike an empty script.
            if (then) {
                then(known === false ? null : known);
            }
            return;
        }
        genericRequest('FlyPatchLoadScript', { name: name }, data => {
            this.savedTexts[name] = data.script;
            this.render();
            if (then) {
                then(data.script);
            }
        }, 0, () => {
            this.savedTexts[name] = false;
            this.render();
            if (then) {
                then(null);
            }
        });
    }

    /** Called by the editor after it saved a script (or deleted one: text false): remember that, and refresh the names. */
    onScriptSaved(name, text) {
        this.savedTexts[name] = text;
        this.refreshSaved();
    }

    /**
     * Writes the scripts with their names and settings into the parameters, entry by entry (FlyPatchList: a single script is written as it
     * is). Rows set to 'None' are written as empty entries, so the rows (and their numbers) stay as the user arranged them. With enableGroup
     * (the user picked or edited a script), turns the FlyPatch group on when there's a script; without it (filling in what the parameters
     * already said), the group stays as it was.
     */
    write(enableGroup = true) {
        let kept = this.entries.filter(e => e.text.trim().length > 0);
        this.scriptInput.value = FlyPatchList.join(this.entries.map(e => e.text));
        if (this.nameInput) {
            this.nameInput.value = FlyPatchList.join(this.entries.map(e => e.name));
        }
        if (this.settingsInput) {
            this.settingsInput.value = FlyPatchList.join(this.entries.map(e => e.settings));
        }
        this.written = this.paramState();
        this.remember();
        this.keepGroupState(() => {
            for (let input of [this.scriptInput, this.nameInput, this.settingsInput]) {
                if (input) {
                    triggerChangeFor(input);
                }
            }
        });
        let groupToggle = document.getElementById('input_group_content_flypatch_toggle');
        if (enableGroup && groupToggle && !groupToggle.checked && kept.length > 0) {
            groupToggle.checked = true;
            triggerChangeFor(groupToggle);
        }
    }

    /**
     * Runs fn (which sends change events for FlyPatch's parameters) and puts the FlyPatch group's switch back as it was: Swarm switches a group
     * on whenever one of its parameters changes, which is right for a user's change but not for FlyPatch filling in its own parameters.
     */
    keepGroupState(fn) {
        let groupToggle = document.getElementById('input_group_content_flypatch_toggle');
        let wasOn = groupToggle ? groupToggle.checked : null;
        fn();
        if (groupToggle && groupToggle.checked != wasOn) {
            groupToggle.checked = wasOn;
            triggerChangeFor(groupToggle);
        }
    }

    /** Key for the browser's record of the FlyPatch parameters (see remember). */
    static storageKey = 'flypatch_params';

    /** The FlyPatch parameters the browser remembers over page reloads, by their keys in the record. Swarm doesn't remember them (DoNotSave). */
    rememberedInputs() {
        return { name: this.nameInput, text: this.scriptInput, settings: this.settingsInput, promptScripts: this.promptScriptsInput };
    }

    /**
     * Remembers the FlyPatch parameters over page reloads: all of them in one record in the browser's local storage, so they always come back
     * together. (Swarm remembers other parameters in one cookie each, which can't hold a script over about 4 KB and then silently keeps an
     * older value, so the parameters could come back from different moments.) Called after every change the group reads or makes.
     */
    remember() {
        let record = { savedAt: Date.now() };
        let inputs = this.rememberedInputs();
        let any = false;
        for (let key of Object.keys(inputs)) {
            record[key] = inputs[key] ? inputs[key].value : '';
            if (record[key]) {
                any = true;
            }
        }
        try {
            if (any) {
                localStorage.setItem(FlyPatchHelper.storageKey, JSON.stringify(record));
            }
            else {
                localStorage.removeItem(FlyPatchHelper.storageKey);
            }
        }
        catch (e) {
            // Storage full or blocked (eg a private window): the parameters just aren't remembered over reloads.
        }
    }

    /**
     * On page load, before the group reads the parameters: puts back the remembered FlyPatch parameters, like Swarm does with its cookies for the
     * others. A record older than Swarm's parameter memory setting ('Parameter Memory Duration') is dropped, as those cookies would have expired.
     */
    restoreRemembered() {
        let inputs = this.rememberedInputs();
        let record = null;
        try {
            record = JSON.parse(localStorage.getItem(FlyPatchHelper.storageKey) || 'null');
        }
        catch (e) {
            record = null;
        }
        let hours = getUserSetting('parametermemorydurationhours', 'none');
        let maxAge = hours == 'none' ? null : parseFloat(hours) * 60 * 60 * 1000;
        if (record && maxAge != null && !(Date.now() - (record.savedAt || 0) <= maxAge)) {
            record = null;
        }
        // The record is the only memory of these parameters: Swarm still applies any cookie left from before they were DoNotSave on each
        // load (and keeps renewing it), so those are deleted and their values ignored.
        for (let key of Object.keys(inputs)) {
            if (inputs[key]) {
                inputs[key].value = record && typeof record[key] == 'string' ? record[key] : '';
            }
        }
        for (let id of ['flypatchscript', 'flypatchscriptname', 'flypatchsettings', 'flypatchpromptscripts']) {
            deleteCookie(`lastparam_input_${id}`);
        }
        // Restarts the record's memory time, as Swarm does for its cookies on each page load.
        this.remember();
    }

    /** Names of the prompt-tag scripts whose copies the FlyPatch Prompt Scripts parameter holds (eg from reused image parameters), or none. */
    carriedPromptScripts() {
        let text = this.promptScriptsInput ? this.promptScriptsInput.value.trim() : '';
        if (!text) {
            return [];
        }
        try {
            let map = JSON.parse(text);
            return map && typeof map == 'object' && !Array.isArray(map) ? Object.keys(map) : [];
        }
        catch (e) {
            return [];
        }
    }

    /** The Generate tab's selected model (its Model parameter), as the requirements check takes it. */
    selectedModel() {
        let elem = document.getElementById('input_model');
        return elem ? elem.value : '';
    }

    /**
     * What a script needs that isn't there, for the selected model: {missing: [{node, source}], models: [{names, folder, from, download}],
     * modelClass: what's wrong with the model kind or null, nodeFolder, choices: {param: [choices]}}. missing and models are null while it's being checked. Checked once per
     * script text and selected model, and only for users who may see ComfyUI's node info (the check needs it).
     */
    requirementsFor(text) {
        let model = this.selectedModel();
        let key = `${model}\n${text}`;
        let known = this.requirements[key];
        // Checked while ComfyUI's node info wasn't loaded yet (eg still starting): check again on a later redraw.
        let stale = known && known.unknownAt && Date.now() - known.unknownAt > 15000;
        if (known && !stale) {
            return known;
        }
        if (Object.keys(this.requirements).length > 50) {
            this.requirements = {};
            this.knownChoices = {};
        }
        // The choices known so far stay while they're checked again, so the dropdowns don't turn into text boxes meanwhile.
        let current = { missing: null, models: null, modelClass: null, nodeFolder: null, choices: this.knownChoices[text] || {} };
        this.requirements[key] = current;
        if (!permissions.hasPermission('comfy_direct_calls')) {
            current.missing = [];
            current.models = [];
            return current;
        }
        genericRequest('FlyPatchMissingNodes', { script: text, model: model }, data => {
            if (this.requirements[key] == current) {
                current.missing = data.missing || [];
                current.models = data.missing_models || [];
                current.modelClass = data.model_class || null;
                current.nodeFolder = data.node_folder || null;
                if (data.available) {
                    current.choices = data.param_choices || {};
                    this.knownChoices[text] = current.choices;
                }
                else {
                    current.unknownAt = Date.now();
                }
                this.render();
            }
        }, 0, () => {
            current.missing = [];
            current.models = [];
        });
        return current;
    }

    /**
     * HTML for a script's missing models ([{names, folder, from, download}]): one line per model with the names it looks for, a link to where
     * to get it, and a Download button (Swarm's model downloader) when the script links the file itself and the user may download models.
     */
    missingModelsHtml(models) {
        let canDownload = permissions.hasPermission('download_models');
        let html = '';
        for (let model of models) {
            let names = model.names || [];
            let others = names.slice(1);
            html += `<div class="flypatch-missing-line">Missing model <b>${escapeHtmlNoBr(names[0] || '')}</b>`;
            if (others.length > 0) {
                html += ` (or ${escapeHtmlNoBr(others.join(', '))})`;
            }
            if (model.folder) {
                html += ` in the ${escapeHtmlNoBr(model.folder)} folder`;
            }
            if (model.from) {
                html += `, from <a href="${escapeHtmlNoBr(model.from)}" target="_blank" rel="noopener noreferrer">${escapeHtmlNoBr(model.from)}</a>`;
                if (model.download && canDownload) {
                    let d = model.download;
                    html += ` <button class="basic-button flypatch-download-model" data-url="${escapeHtmlNoBr(d.url)}" data-type="${escapeHtmlNoBr(d.type)}" data-name="${escapeHtmlNoBr(d.name)}">Download</button>`;
                }
            }
            else {
                html += ': download it and put it in that model folder';
            }
            html += '</div>';
        }
        return html;
    }

    /** HTML for everything a script needs that isn't there: the right kind of model (modelClass: what's wrong, or null), then nodes (missingNodesHtml), then models (missingModelsHtml). */
    missingHtml(nodes, models, nodeFolder = null, modelClass = null) {
        let html = '';
        if (modelClass) {
            html += `<div class="flypatch-missing-line">${escapeHtmlNoBr(modelClass.charAt(0).toUpperCase() + modelClass.substring(1))}.</div>`;
        }
        return html + (nodes && nodes.length > 0 ? this.missingNodesHtml(nodes, nodeFolder) : '') + (models && models.length > 0 ? this.missingModelsHtml(models) : '');
    }

    /**
     * HTML for a script's missing nodes ([{node, source}]): one line per node pack, with an Install button when the script names the pack's
     * repository ('require node ... from') and the user may install node packs, plus how to install it by hand (into nodeFolder, ComfyUI's
     * custom_nodes folder, when known). Otherwise how to get it.
     */
    missingNodesHtml(missing, nodeFolder = null) {
        let bySource = {};
        let unknown = [];
        for (let entry of missing) {
            if (entry.source) {
                bySource[entry.source] = (bySource[entry.source] || []).concat([entry.node]);
            }
            else {
                unknown.push(entry.node);
            }
        }
        let canInstall = permissions.hasPermission('manage_extensions');
        let html = '';
        for (let source of Object.keys(bySource)) {
            let nodes = bySource[source].join(', ');
            html += `<div class="flypatch-missing-line">Missing ${escapeHtmlNoBr(nodes)}, from <a href="${escapeHtmlNoBr(source)}" target="_blank" rel="noopener noreferrer">${escapeHtmlNoBr(source)}</a>`;
            html += canInstall ? ` <button class="basic-button flypatch-install-nodes" data-url="${escapeHtmlNoBr(source)}" data-nodes="${escapeHtmlNoBr(nodes)}">Install</button>` : ' (an admin can install it)';
            let where = nodeFolder ? `<code>${escapeHtmlNoBr(nodeFolder)}</code>` : `your ComfyUI's <code>custom_nodes</code> folder`;
            html += `<details class="flypatch-manual-install"><summary>Install by hand</summary>`
                + `In ${where}, run <code>git clone ${escapeHtmlNoBr(source)}</code> (or download it from that page as a ZIP and unpack it there). `
                + `If it has a <code>requirements.txt</code>, install that with ComfyUI's Python. Then restart Swarm.</details>`;
            html += '</div>';
        }
        if (unknown.length > 0) {
            html += `<div class="flypatch-missing-line">Missing ${escapeHtmlNoBr(unknown.join(', '))}: install the node pack that provides it, eg with ComfyUI-Manager in the Comfy Workflow tab.</div>`;
        }
        return html;
    }

    /**
     * Makes the Install and Download buttons from missingHtml inside an element work. onInstalled is called once ComfyUI is back with the
     * installed nodes, or once a model is downloaded.
     */
    bindInstallButtons(root, onInstalled) {
        for (let button of root.querySelectorAll('.flypatch-install-nodes')) {
            button.addEventListener('click', e => {
                e.stopPropagation();
                this.installNodes(button, onInstalled);
            });
        }
        for (let button of root.querySelectorAll('.flypatch-download-model')) {
            button.addEventListener('click', e => {
                e.stopPropagation();
                this.downloadModel(button, onInstalled);
            });
        }
    }

    /** Asks for confirmation, then has Swarm's model downloader fetch the model of a Download button, showing its progress on the button. */
    downloadModel(button, onDone) {
        let data = { url: button.dataset.url, type: button.dataset.type, name: button.dataset.name };
        if (!confirm(`Download the model '${data.name}' into Swarm's ${data.type} folder, from:\n${data.url} ?`)) {
            return;
        }
        button.disabled = true;
        button.textContent = 'Downloading...';
        makeWSRequest('DoModelDownloadWS', data, update => {
            if (update.success) {
                button.textContent = 'Downloaded';
                if (typeof refreshParameterValues == 'function') {
                    refreshParameterValues(true);
                }
                if (onDone) {
                    onDone();
                }
            }
            else if (update.current_percent != null) {
                button.textContent = `Downloading... ${roundToStr(update.current_percent * 100, 1)}%`;
            }
        }, 0, e => {
            showError(`Downloading ${data.name} failed: ${e}`);
            button.disabled = false;
            button.textContent = 'Download';
        });
    }

    /**
     * After installing a node pack: waits for ComfyUI to restart (its node info goes away, then comes back), then checks the nodes are there.
     * Calls back with the nodes still missing ([] when all are there), or null if ComfyUI didn't come back in time.
     */
    waitForNodes(nodes, then) {
        let script = `require node ${nodes.map(n => JSON.stringify(n)).join(', ')}`;
        let started = Date.now();
        let sawRestart = false;
        let check = () => {
            genericRequest('FlyPatchMissingNodes', { script: script }, data => {
                let waited = Date.now() - started;
                if (!data.available) {
                    sawRestart = true;
                }
                // Until the restart shows (or 30s pass), the node info may still be from before the install.
                let ready = data.available && (sawRestart || waited > 30000);
                if (ready) {
                    then((data.missing || []).map(m => m.node));
                }
                else if (waited > 5 * 60 * 1000) {
                    then(null);
                }
                else {
                    setTimeout(check, 3000);
                }
            }, 0, () => setTimeout(check, 3000));
        };
        setTimeout(check, 3000);
    }

    /** Asks for confirmation, then has Swarm install the node pack of an Install button (cloning it and restarting ComfyUI). */
    installNodes(button, onInstalled) {
        let url = button.dataset.url;
        let question = `Install the ComfyUI node pack ${url} ?\n\nIt provides: ${button.dataset.nodes}.\n\n`
            + `This downloads and runs third-party code from that repository, so only install packs you trust.\n`
            + `The ComfyUI backends restart afterwards, which interrupts any generation that's running.`;
        if (!confirm(question)) {
            return;
        }
        button.disabled = true;
        button.textContent = 'Installing...';
        genericRequest('FlyPatchInstallNodes', { url: url }, () => {
            button.textContent = 'Installed, waiting for ComfyUI to restart...';
            this.waitForNodes(button.dataset.nodes.split(', '), stillMissing => {
                if (stillMissing == null) {
                    showError(`The node pack was installed, but ComfyUI hasn't come back after restarting. Check the server's log (Server -> Logs).`);
                }
                else if (stillMissing.length > 0) {
                    showError(`ComfyUI restarted, but it still doesn't have ${stillMissing.join(', ')}. It probably failed to load the node pack ${url}: `
                        + `check the server's log (Server -> Logs) for errors while ComfyUI started, often a missing Python package.`);
                }
                if (onInstalled) {
                    onInstalled();
                }
            });
        }, 0, e => {
            showError(`${e}`);
            button.disabled = false;
            button.textContent = 'Install';
        });
    }

    /** A script's text for telling whether it differs from its saved version: settings and indentation style (tabs or spaces) don't count. */
    comparableText(text) {
        return FlyPatchCodeKeys.tabsForSpaces(FlyPatchParamControls.withoutParamValues(text)).trim();
    }

    /** Notes about the script: settings it has no 'param' for, not saved on this server, or changed from the saved script (settings aside). */
    notes(entry) {
        let notes = [];
        let names = FlyPatchParamControls.paramsOf(entry.text).map(p => p.name);
        let unknown = Object.keys(FlyPatchParamControls.parseSettings(entry.settings)).filter(n => !names.includes(n));
        if (unknown.length > 0) {
            notes.push({ text: `settings this script doesn't have (ignored): ${unknown.join(', ')}`, kind: 'warn' });
        }
        // The script dropdown says it in short ('Edited: name', '(not saved here)'); this says what it means.
        let status = this.savedStatus(entry);
        if (status == 'missing') {
            notes.push({ text: 'this server has no saved script of that name: the copy in the parameters runs', kind: 'warn' });
        }
        else if (status == 'edited') {
            notes.push({ text: 'differs from the saved script: the edited copy in the parameters runs', kind: 'info' });
        }
        return notes;
    }

    /**
     * How the script compares with the saved script of its name: 'same', 'edited', 'missing' (no saved script of that name here), 'custom'
     * (no name), or 'unknown' while the saved scripts are still loading.
     */
    savedStatus(entry) {
        if (!entry.name) {
            return 'custom';
        }
        let saved = this.savedTexts[entry.name];
        if (saved === false || (this.savedNames && !this.savedNames.includes(entry.name))) {
            return 'missing';
        }
        if (typeof saved != 'string') {
            return 'unknown';
        }
        return this.comparableText(saved) == this.comparableText(entry.text) ? 'same' : 'edited';
    }

    /**
     * Opens the editor on script i. 'Apply & Close' puts the edited text back (with the saved script it now matches, if any); applying an
     * empty text leaves the row as 'None'. The editor previews with this script's own settings.
     */
    edit(i) {
        let entry = this.entries[i];
        let saved = this.savedTexts[entry.name];
        flyPatchEditor.open({
            text: entry.text,
            name: entry.name,
            settings: entry.settings,
            savedText: typeof saved == 'string' ? saved : null,
            apply: (text, name) => {
                let index = this.entries.indexOf(entry);
                if (index < 0) {
                    return;
                }
                this.entries[index] = { name: text.trim().length > 0 ? (name || '') : '', text: text, settings: this.settingsFor(entry.settings, text) };
                this.write();
                this.render();
            }
        });
    }

    /** Moves script i one place up (by -1) or down (by 1) in the order they run, if there's room. */
    moveEntry(i, by) {
        let to = i + by;
        if (to < 0 || to >= this.entries.length) {
            return;
        }
        let moved = this.entries[i];
        this.entries[i] = this.entries[to];
        this.entries[to] = moved;
        this.write();
        this.render();
    }

    /** Removes script i (the only one becomes 'None'). */
    removeEntry(i) {
        if (this.entries.length > 1) {
            this.entries.splice(i, 1);
        }
        else {
            this.entries = [this.emptyEntry()];
        }
        this.write();
        this.render();
    }

    /** The script's description (its first line, when that's a comment) under its dropdown, or nothing. The code itself is in the editor. */
    descriptionHtml(entry) {
        let first = entry.text.split('\n').find(l => l.trim().length > 0) || '';
        let description = first.trim().startsWith('#') ? first.trim().replace(/^#+\s*/, '') : '';
        return description ? `<div class="flypatch-script-desc">${escapeHtmlNoBr(description)}</div>` : '';
    }

    /**
     * HTML for script i's row: its dropdown, its description, notes and what it needs that isn't there, the Edit button (and a remove
     * button when there are several), then a place for its settings controls.
     */
    rowHtml(i) {
        let entry = this.entries[i];
        let several = this.entries.length > 1;
        let hasScript = entry.text.trim().length > 0;
        let names = this.savedNames || [];
        // 'None' empties the row (only Remove takes it out). A script that isn't a saved one gets its own 'Custom script' entry,
        // which just shows it. The chosen entry says where the script that runs comes from: the saved script as it is, an edited copy of it, or
        // a copy that came with the parameters (a preset, an image's metadata) of a script this server doesn't have.
        // An edited copy gets its own entry at the top ('Edited: name'), so the plain name below stays the saved script: picking it goes back to that.
        let status = hasScript ? this.savedStatus(entry) : null;
        let isCustom = hasScript && !entry.name;
        let isEdited = hasScript && !!entry.name && status == 'edited';
        let values = [''];
        let labels = ['None'];
        if (isCustom || isEdited) {
            values.push(FlyPatchHelper.customValue);
            labels.push(isCustom ? 'Custom script (not saved)' : `Edited: ${entry.name}`);
        }
        values = values.concat(names);
        labels = labels.concat(names);
        if (entry.name && !names.includes(entry.name)) {
            values.push(entry.name);
            labels.push(status == 'missing' ? `${entry.name} (not saved here)` : entry.name);
        }
        let id = `flypatch_script_select_${i}`;
        let label = several ? `Script ${i + 1}` : 'Script';
        let description = several ? 'A saved FlyPatch script to apply. The scripts run from top to bottom, each one working on what the ones before it did. Edit Script opens the FlyPatch editor on it.'
            : 'The saved FlyPatch script to apply. Edit Script opens the FlyPatch editor on it (or on a new script).';
        let current = isCustom || isEdited ? FlyPatchHelper.customValue : entry.name;
        let html = `<div class="flypatch-script-row" data-index="${i}">`;
        html += makeGenericPopover(id, label, 'dropdown', description, '') + makeDropdownInput(null, id, '', label, description, values, current, false, true, labels, true);
        if (hasScript) {
            html += this.descriptionHtml(entry);
        }
        let notes = hasScript ? this.notes(entry).map(n => n.text) : [];
        if (notes.length > 0) {
            html += `<div class="flypatch-group-info">${escapeHtmlNoBr(notes.join(' · '))}</div>`;
        }
        if (hasScript) {
            let needs = this.requirementsFor(entry.text);
            let missingHtml = this.missingHtml(needs.missing, needs.models, needs.nodeFolder, needs.modelClass);
            if (missingHtml) {
                html += `<div class="flypatch-group-info">${missingHtml}</div>`;
            }
        }
        html += `<div class="flypatch-row-buttons"><button class="basic-button flypatch-script-edit">Edit Script</button>`;
        if (several) {
            // Grayed out at the ends, where there's nowhere to move.
            let first = i == 0 ? ' disabled' : '';
            let last = i == this.entries.length - 1 ? ' disabled' : '';
            html += `<button class="basic-button flypatch-script-move" data-move="-1" title="Move this script up: it runs earlier"${first}>&#x25B2;</button>`;
            html += `<button class="basic-button flypatch-script-move" data-move="1" title="Move this script down: it runs later"${last}>&#x25BC;</button>`;
            html += `<button class="basic-button flypatch-script-remove" title="Remove this script">Remove</button>`;
        }
        html += `</div><div class="flypatch-param-controls"></div></div>`;
        return html;
    }

    /** Makes script i's row (from rowHtml) work: its dropdown, buttons and settings controls. */
    bindRow(i, row) {
        let select = row.querySelector('select');
        let entry = this.entries[i];
        select.addEventListener('change', () => {
            let name = select.value;
            if (name == FlyPatchHelper.customValue) {
                return;
            }
            if (!name) {
                // 'None' just empties the row: it does nothing until a script is picked, and only Remove takes it out.
                let index = this.entries.indexOf(entry);
                if (index >= 0) {
                    this.entries[index] = this.emptyEntry();
                }
                this.write();
                this.render();
                return;
            }
            // Another script starts from its own defaults.
            delete this.savedTexts[name];
            this.loadSaved(name, text => {
                let index = this.entries.indexOf(entry);
                if (text == null || index < 0) {
                    this.render();
                    return;
                }
                this.entries[index] = { name: name, text: text, settings: '' };
                this.write();
                this.render();
            });
        });
        row.querySelector('.flypatch-script-edit').addEventListener('click', () => this.edit(i));
        let remove = row.querySelector('.flypatch-script-remove');
        if (remove) {
            remove.addEventListener('click', () => this.removeEntry(i));
        }
        for (let move of row.querySelectorAll('.flypatch-script-move')) {
            move.addEventListener('click', () => this.moveEntry(i, parseInt(move.dataset.move)));
        }
        new FlyPatchParamControls(row.querySelector('.flypatch-param-controls'), `flypatch_param_${i}`, () => this.entries[i].text, () => this.currentSettings(i), (param, value) => this.setSetting(i, param, value), () => entry.text.trim() ? this.requirementsFor(entry.text).choices : {});
    }

    /** Draws the group with Swarm's own inputs: a row per script (see rowHtml), then '+ Add script' for another one to run after them. */
    render() {
        if (!this.root) {
            return;
        }
        let html = '';
        for (let i = 0; i < this.entries.length; i++) {
            html += this.rowHtml(i);
        }
        this.shownPromptScripts = this.promptScriptsInput ? this.promptScriptsInput.value : '';
        let carried = this.carriedPromptScripts();
        if (carried.length > 0) {
            let labels = carried.map(name => this.savedNames && !this.savedNames.includes(name) ? `${name} (not saved here)` : name);
            html += `<div class="flypatch-group-info flypatch-prompt-scripts">Prompt tags use the copies kept in these parameters: ${escapeHtmlNoBr(labels.join(', '))}
                <button class="basic-button flypatch-prompt-scripts-clear" title="Forget the kept copies, so prompt tags use the saved scripts">Use saved scripts</button></div>`;
        }
        html += `<button class="basic-button flypatch-script-add" title="Add another script, which runs after the ones above">+ Add script</button>`;
        this.root.innerHTML = html;
        this.root.classList.toggle('flypatch-several', this.entries.length > 1);
        let rows = this.root.querySelectorAll('.flypatch-script-row');
        for (let i = 0; i < rows.length; i++) {
            this.bindRow(i, rows[i]);
        }
        let add = this.root.querySelector('.flypatch-script-add');
        if (add) {
            add.addEventListener('click', () => {
                this.entries.push(this.emptyEntry());
                // Stored right away, so the new row stays (eg over a page reload) until Remove takes it out.
                this.write(false);
                this.render();
            });
        }
        this.bindInstallButtons(this.root, () => {
            this.requirements = {};
            this.render();
        });
        let clearCarried = this.root.querySelector('.flypatch-prompt-scripts-clear');
        if (clearCarried) {
            clearCarried.addEventListener('click', () => {
                this.promptScriptsInput.value = '';
                this.keepGroupState(() => triggerChangeFor(this.promptScriptsInput));
            });
        }
    }
}

flyPatchHelper = new FlyPatchHelper();
