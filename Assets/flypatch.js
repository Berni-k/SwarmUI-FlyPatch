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
                    <div class="flypatch-row flypatch-bar">
                        <span class="flypatch-title">FlyPatch Editor</span>
                        <select class="flypatch-file-select" title="Saved scripts. Choose one to load it, or (New script) to start a new one."></select>
                        <input type="text" class="auto-input-text flypatch-name-input" placeholder="New script name..." title="Name for the new script. Use / for subfolders.">
                        <button class="basic-button flypatch-save-button" title="Save to disk (Ctrl+S)">Save</button>
                        <button class="basic-button flypatch-saveas-button" title="Save as a new script">Save As</button>
                        <button class="basic-button flypatch-delete-button" title="Delete this saved script">Delete</button>
                        <span class="flypatch-muted flypatch-file-status"></span>
                        <span class="flypatch-grow"></span>
                        <button class="basic-button flypatch-apply-button" title="Put this script into the FlyPatch Script parameter and close">Apply &amp; Close</button>
                        <button class="basic-button flypatch-close-button" title="Close without changing the parameter">Close</button>
                    </div>
                    <div class="flypatch-grow flypatch-panes">
                        <div class="flypatch-col flypatch-grow flypatch-left">
                            <div class="flypatch-grow flypatch-editor-area">
                                <div class="flypatch-gutter"><div class="flypatch-gutter-inner"></div></div>
                                <div class="flypatch-grow flypatch-editor-host"><textarea class="flypatch-editor-textarea" wrap="off" spellcheck="false" autocomplete="off" placeholder="# Type your FlyPatch script here"></textarea></div>
                            </div>
                            <div class="flypatch-scroll flypatch-messages"></div>
                        </div>
                        <div class="flypatch-col flypatch-grow">
                            <div class="flypatch-row flypatch-bar">
                                <label title="Show the workflow with the patch applied (untick to see Swarm's original workflow)"><input type="checkbox" class="flypatch-patched-check" checked> Patched</label>
                                <label title="Re-generate the preview shortly after each edit"><input type="checkbox" class="flypatch-live-check" checked> Live</label>
                                <button class="basic-button flypatch-refresh-button" title="Re-generate the preview (Ctrl+Enter)">Refresh</button>
                                <input type="text" class="auto-input-text flypatch-wf-filter" placeholder="Filter nodes...">
                                <span class="flypatch-muted flypatch-wf-stats"></span>
                                <span class="flypatch-link flypatch-line-info" title="Nodes the line at the cursor works on (click to scroll to them)"></span>
                            </div>
                            <div class="flypatch-grow flypatch-scroll flypatch-wf-scroll"></div>
                            <div class="flypatch-row flypatch-bar flypatch-bar-footer">
                                <button class="basic-button flypatch-add-node-button" title="Search for a node class and insert a line that creates it">+ Add node</button>
                                <button class="basic-button flypatch-add-hook-button" title="Insert an 'on hook:' block, which runs at one point in Swarm's build and changes what Swarm builds on through its slots">+ Add hook</button>
                                <button class="basic-button flypatch-diff-button" title="Compare a workflow you changed in ComfyUI with Swarm's, and get a patch for the differences">Diff workflow</button>
                                <button class="basic-button flypatch-comfy-button" title="Load the workflow shown here (patched or original) into the Comfy Workflow tab">To ComfyUI</button>
                                <span class="flypatch-muted">Tip: the wrench on a node, input or output inserts a patch line for it at the cursor. The purple hook marks what a hook's slot holds.</span>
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
            this.menu.show(button, this.snippets.actionsFor(target), (code, item) => this.insertSnippet(code, !!item.topLevel));
        };
        this.view.onHook = (target, button) => {
            this.picker.close();
            this.menu.show(button, this.snippets.hookMenuFor(target), code => this.insertSnippet(code));
        };
        q('.flypatch-add-hook-button').addEventListener('click', e => {
            this.picker.close();
            if (this.menu.isOpen() && this.menu.anchor == e.currentTarget) {
                this.menu.close();
                return;
            }
            this.menu.show(e.currentTarget, this.snippets.hookMenu(), code => this.insertSnippet(code));
        });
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
     * @param topLevel True for a snippet that must not go inside an 'on' block (see insertTopLevelSnippet), eg removing one of Swarm's nodes.
     */
    insertSnippet(code, topLevel = false) {
        if (topLevel || this.snippetOpensBlock(code)) {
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
        // The editor's text as the only script, with its own settings, or no script for Swarm's original. No script names: a name without
        // text would make the saved script of that name run.
        let values = { text: patched ? this.textarea.value : '', name: '', settings: patched && this.target ? this.target.settings || '' : '' };
        this.kept = { targetText: this.target ? this.target.text : '', text: this.textarea.value, file: this.currentFile, fileText: this.fileText };
        this.autocomplete.close();
        this.diffDialog.close();
        $(this.modal).modal('hide');
        // Opening the tab starts loading its editor the first time.
        tab.click();
        this.importIntoComfy(values, patched, Date.now());
    }

    /**
     * Waits for the Comfy Workflow tab's editor to be ready (it loads on first visit), then has Swarm's own 'Import From Generate Tab'
     * (comfyImportWorkflow) build and load the workflow, with the given values in the FlyPatch parameters for that moment.
     * @param values {text, name, settings}: what the FlyPatch Script, Script Name and Settings parameters hold for the import.
     * @param patched True if the FlyPatch group has to be on for it (so the script is part of the input).
     */
    importIntoComfy(values, patched, started) {
        // Swarm removes the tab's loading spinner once ComfyUI's editor is ready.
        if (!hasComfyLoaded || document.getElementById('comfy_workflow_loadspinner')) {
            if (Date.now() - started > 60000) {
                showError('The Comfy Workflow tab didn\'t finish loading, so the workflow couldn\'t be put there.');
                return;
            }
            setTimeout(() => this.importIntoComfy(values, patched, started), 250);
            return;
        }
        flyPatchHelper.withParams(values, patched, () => comfyImportWorkflow());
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
            html += `<div class="${i == this.errorLine ? 'flypatch-tone-error flypatch-tone-text flypatch-tint' : ''}">${i}</div>`;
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
        this.setFileStatusWarning(dirty && this.textarea.value.length > 0);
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
        this.setFileStatusWarning(isError);
        clearTimeout(this.statusTimer);
        this.statusTimer = setTimeout(() => this.updateFileStatus(), 4000);
    }

    /** Shows the top bar's status text in the warning color (unsaved changes, errors), or plain. */
    setFileStatusWarning(warn) {
        this.fileStatus.classList.toggle('flypatch-tone-warn', warn);
        this.fileStatus.classList.toggle('flypatch-tone-text', warn);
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
            html += `<div class="flypatch-msg flypatch-lines flypatch-tone-error flypatch-tone-text flypatch-tint" data-line="${this.errorLine}">${escapeHtmlNoBr(data.patch_error)}${note}</div>`;
        }
        if (data.original_error) {
            html += `<div class="flypatch-msg flypatch-lines flypatch-tone-error flypatch-tone-text flypatch-tint">Swarm couldn't build the workflow for the current parameters: ${escapeHtmlNoBr(data.original_error)}</div>`;
        }
        let missingHtml = flyPatchHelper.missingHtml(data.missing_nodes, data.missing_models);
        if (missingHtml) {
            html += `<div class="flypatch-msg flypatch-stack">${missingHtml}</div>`;
        }
        for (let msg of data.messages || []) {
            let line = msg.line ? `<span class="flypatch-muted flypatch-mono">line ${msg.line}</span>` : '';
            if (msg.kind == 'dump') {
                html += `<details class="flypatch-msg" data-line="${msg.line}"><summary>${line} log (nodes)</summary><pre class="flypatch-code">${escapeHtmlNoBr(msg.text)}</pre></details>`;
            }
            else {
                let tone = msg.kind == 'warning' ? ' flypatch-tone-warn flypatch-tone-text' : '';
                html += `<div class="flypatch-msg flypatch-lines${tone}" data-line="${msg.line}">${line} ${escapeHtmlNoBr(msg.text)}</div>`;
            }
        }
        if (html == '' && data.patched) {
            html = `<div class="flypatch-msg flypatch-tone-ok flypatch-tone-text">Patch OK.</div>`;
        }
        this.messages.innerHTML = html;
        // After a model download, preview again (after a node pack install, Swarm's refresh does that).
        flyPatchHelper.bindInstallButtons(this.messages, () => this.runPreview());
        this.updateGutter();
    }
}

flyPatchEditor = new FlyPatchEditor();

/**
 * A popup saying how to get a node pack or a model by hand, for the Manual Download buttons: shown when Swarm can't do it itself (a node pack
 * FlyPatch doesn't vouch for, a link that isn't a direct file, a folder Swarm doesn't download into) or the user isn't allowed to.
 */
class FlyPatchManualDialog {
    constructor() {
        /** The popup's overlay element while it's shown, else null. */
        this.elem = null;
        /** Where Swarm puts each of ComfyUI's model folders by default, inside its 'Models' folder. Other folders keep their own name there. */
        this.swarmFolders = { checkpoints: 'Stable-Diffusion', loras: 'Lora', vae: 'VAE', embeddings: 'Embeddings', controlnet: 'controlnet', clip: 'text_encoders', text_encoders: 'text_encoders', clip_vision: 'clip_vision' };
        // Escape closes it, before the editor (whose modal ignores Escape) or anything else sees the key.
        document.addEventListener('keydown', e => {
            if (e.key == 'Escape' && this.elem) {
                e.preventDefault();
                e.stopPropagation();
                this.close();
            }
        }, true);
    }

    /**
     * Shows the popup with a title and body HTML. It goes inside the open FlyPatch editor if there is one, so the editor's modal doesn't take
     * the focus back from it.
     */
    show(title, bodyHtml) {
        this.close();
        let html = `<div class="flypatch-panel flypatch-dialog" role="dialog" aria-label="${escapeHtmlNoBr(title)}">${FlyPatchPopup.dialogHeadHtml(title)}<div class="flypatch-dialog-body flypatch-stack">${bodyHtml}</div></div>`;
        this.elem = createDiv(null, 'flypatch-overlay', html);
        this.elem.addEventListener('click', e => {
            if (e.target == this.elem || e.target.closest('.flypatch-dialog-x')) {
                this.close();
                return;
            }
            let copy = e.target.closest('.flypatch-manual-copy');
            if (copy) {
                copyText(copy.dataset.text);
                doNoticePopover('Copied!', 'notice-pop-green');
            }
        });
        (document.querySelector('.flypatch-modal.show') || document.body).appendChild(this.elem);
    }

    /** Closes the popup, if shown. */
    close() {
        if (this.elem) {
            // Swarm keeps a list of open '?' popovers and looks each one up by ID on the next click: close ours before they leave the page.
            for (let pop of this.elem.querySelectorAll('.sui-popover')) {
                if (pop.dataset.visible == 'true') {
                    hidePopover(pop.id.substring('popover_'.length));
                }
            }
            this.elem.remove();
            this.elem = null;
        }
    }

    /** HTML for Swarm's '?' help button (as on its parameters) and the popover it opens, with a name and a plain-text explanation. */
    helpHtml(id, name, text) {
        return `<span class="auto-input-qbutton info-popover-button" onclick="doPopover('${id}', arguments[0])">?</span><div class="sui-popover sui-info-popover" id="popover_${id}"><b>${escapeHtmlNoBr(name)}</b>:<br>&emsp;${escapeHtmlNoBr(text)}</div>`;
    }

    /**
     * HTML for a command (or URL) to copy, with a Copy button, and optionally a short label in front of it (eg 'Win:'). Labels are padded to
     * the same width (the line is monospace), so the commands under each other line up.
     */
    commandHtml(command, label = '') {
        let labelHtml = label ? `<span class="flypatch-muted">${escapeHtmlNoBr(label.padEnd(6, ' '))}</span>` : '';
        return `<div class="flypatch-code flypatch-row flypatch-lines">${labelHtml}<code class="flypatch-grow">${escapeHtmlNoBr(command)}</code><button class="basic-button small-button flypatch-manual-copy" data-text="${escapeHtmlNoBr(command)}" title="Copy">Copy</button></div>`;
    }

    /** HTML for a link that opens in a new tab. */
    linkHtml(url) {
        return `<a href="${escapeHtmlNoBr(url)}" target="_blank" rel="noopener noreferrer">${escapeHtmlNoBr(url)}</a>`;
    }

    /**
     * Shows how to install a node pack by hand: clone it into ComfyUI's custom_nodes folder, install its requirements, restart ComfyUI.
     * @param source The pack's repository URL (from the script's 'require node ... from').
     * @param nodes The missing node classes it provides, as text.
     * @param trusted True for a pack Swarm can install (so the user just isn't allowed to), false for one FlyPatch doesn't vouch for.
     */
    showNodePack(source, nodes, trusted) {
        let folder = source.replace(/\/+$/, '').split('/').pop().replace(/\.git$/, '');
        let html = '';
        if (trusted) {
            html += `<p>Your account can't install node packs. Ask an admin, or install it yourself:</p>`;
        }
        else {
            html += `<p>FlyPatch doesn't vouch for this pack, so Swarm won't install it. Check its code first: node packs run with full access to the server.</p>`;
        }
        html += `<p>${this.linkHtml(source)}<br>Provides: <code>${escapeHtmlNoBr(nodes)}</code></p>`;
        html += `<p><b>With ComfyUI-Manager:</b></p>`;
        html += '<ol>';
        html += `<li>In <b>Custom Nodes Manager</b>, search for it. If it isn't listed, use <b>Install via Git URL</b> with:${this.commandHtml(source)}</li>`;
        html += `<li>Restart ComfyUI. Manager installs the requirements itself.</li>`;
        html += '</ol>';
        html += `<p class="flypatch-section"><b>By hand:</b></p>`;
        html += '<ol>';
        html += `<li>In ComfyUI's <code>custom_nodes</code> folder${this.helpHtml('flypatch_custom_nodes', 'custom_nodes', `ComfyUI's custom_nodes folder. For the ComfyUI Swarm installed itself, inside the SwarmUI folder: dlbackend/comfy/ComfyUI/custom_nodes on Windows, dlbackend/ComfyUI/custom_nodes on Linux and macOS. For a ComfyUI of your own, its own custom_nodes folder.`)}:${this.commandHtml(`git clone ${source}`)}</li>`;
        html += `<li>If it has a <code>requirements.txt</code>, from inside <code>${escapeHtmlNoBr(folder)}</code>, with ComfyUI's Python${this.helpHtml('flypatch_comfy_python', 'ComfyUI\'s Python', 'The Python that ComfyUI runs with. These commands are for the ComfyUI Swarm installed itself (the Linux one also works on macOS). For a ComfyUI of your own, use the Python it runs with.')}:${this.commandHtml('..\\..\\..\\python_embeded\\python.exe -s -m pip install -r requirements.txt', 'Win:')}${this.commandHtml('../../venv/bin/python -m pip install -r requirements.txt', 'Linux:')}</li>`;
        html += `<li>Restart ComfyUI: <b>Server</b> › <b>Backends</b> › <b>Restart All Backends</b>.</li>`;
        html += '</ol>';
        this.show(`Install ${folder} by hand`, html);
    }

    /**
     * Shows how to get a missing model by hand: download it from the script's link and put it in Swarm's model folder for it.
     * @param model {names, folder, from, download} from the requirements check (FlyPatchAPI.MissingModels).
     */
    showModel(model) {
        let names = model.names || [];
        let html = '';
        if (model.download) {
            html += `<p>Your account isn't allowed to download models. Ask an admin to download it with the Download button here, or, if you can reach the server's files:</p>`;
        }
        else if (model.from) {
            html += `<p>Swarm can't download this one itself: it only takes a direct link to a <code>.safetensors</code> or <code>.gguf</code> file, into one of its own model folders.</p>`;
        }
        else {
            html += `<p>The script doesn't say where to get this model. Look for it by name, eg on Hugging Face or CivitAI.</p>`;
        }
        html += `<p>Looked for as: ${names.map(n => `<code>${escapeHtmlNoBr(n)}</code>`).join(', ')} (a <code>*</code> matches anything)</p>`;
        html += '<ol>';
        if (model.from) {
            html += `<li>Download the file from ${this.linkHtml(model.from)}</li>`;
        }
        else {
            html += `<li>Download the model file.</li>`;
        }
        let folder = (model.folder || '').replaceAll('\\', '/').replace(/^\/+|\/+$/g, '');
        if (folder) {
            let root = folder.split('/')[0];
            let rest = folder.substring(root.length);
            let swarmFolder = `Models/${this.swarmFolders[root.toLowerCase()] || root}${rest}`;
            html += `<li>Put it in <code>${escapeHtmlNoBr(swarmFolder)}</code> inside the SwarmUI folder, named so it matches one of the names above. That's Swarm's default; the server's settings may use another model folder (<b>Server</b> tab, <b>Server Configuration</b>, <b>Paths</b>).</li>`;
        }
        else {
            html += `<li>Put it in Swarm's model folder for its kind, inside the SwarmUI folder (eg <code>Models/Lora</code> for a LoRA), named so it matches one of the names above.</li>`;
        }
        html += `<li>Refresh Swarm's model lists (the refresh button by the parameters). FlyPatch checks again.</li>`;
        html += '</ol>';
        this.show(`Download ${names[0] || 'the model'} by hand`, html);
    }
}

flyPatchManualDialog = new FlyPatchManualDialog();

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
        /** Swarm's setup steps for the controls rowHtml made, run once render has put them on the page. */
        this.rowRunnables = [];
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
        /** How many Install buttons were made so far, for their unique element IDs. */
        this.installButtonCount = 0;
        postParamBuildSteps.push(() => this.attach());
        // Swarm's refresh also reloads ComfyUI's lists, so check again what scripts need and what their dropdowns offer. Swarm also refreshes
        // by itself once ComfyUI is back after installing a node pack.
        refreshParamsExtra.push(() => {
            this.requirements = {};
            this.render();
            if (flyPatchEditor.isOpen()) {
                flyPatchEditor.loadNodeInfo();
                flyPatchEditor.runPreview(false);
            }
        });
        // Resetting parameters (also done when reusing an image's parameters) sets values in toggled groups without change events, which
        // would leave the group showing a script the parameter no longer has. Swarm runs these callbacks after every reset and reuse.
        hideParamCallbacks.push(() => this.syncFromParams());
        promptTabComplete.registerPrefix('flypatch', 'Run a saved FlyPatch script on this generation', prefix => {
            return promptTabComplete.getOrderedMatches(this.savedNames || [], prefix.toLowerCase());
        });
        promptTabComplete.registerPrefix('flypatch[setting=value]', 'Run a saved FlyPatch script with some of its settings changed', prefix => {
            return ['\nUse like "<flypatch[amount=0.8, method=lanczos]:sharpen>" to run the saved script "sharpen" with those values for its \'param\' settings.', '\nThe scripts a prompt ran are kept in the image\'s parameters, so reusing them runs the same scripts on any server.'];
        });
    }

    /** Hides Swarm's own fields for the two parameters (they keep the values) and shows the dropdown instead. */
    attach() {
        let scriptInput = document.getElementById('input_flypatchscript');
        if (!scriptInput || scriptInput.dataset.flypatchAttached) {
            return;
        }
        scriptInput.dataset.flypatchAttached = 'true';
        this.scriptInput = scriptInput;
        this.nameInput = document.getElementById('input_flypatchscriptname');
        let scriptBox = scriptInput.closest('.auto-input') || scriptInput;
        this.root = createDiv(null, 'flypatch-group flypatch-stack');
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
        }, 0);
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
     * Runs fn (which reads the generate parameters, eg Swarm's comfyImportWorkflow) with other values in the FlyPatch Script, Script Name and
     * Settings parameters, then puts them back. All of it happens at once and without change events, so neither the page nor the group react.
     * @param values {text, name, settings}: the values to use.
     * @param groupOn True to also count the FlyPatch group as switched on meanwhile, so the values are part of the generate parameters.
     */
    withParams(values, groupOn, fn) {
        let inputs = [[this.scriptInput, values.text], [this.nameInput, values.name], [this.settingsInput, values.settings]].filter(pair => pair[0]);
        let old = inputs.map(pair => pair[0].value);
        let groupToggle = document.getElementById('input_group_content_flypatch_toggle');
        let wasOn = groupToggle ? groupToggle.checked : null;
        try {
            for (let [input, value] of inputs) {
                input.value = value;
            }
            if (groupOn && groupToggle) {
                groupToggle.checked = true;
            }
            fn();
        }
        finally {
            for (let i = 0; i < inputs.length; i++) {
                inputs[i][0].value = old[i];
            }
            if (groupToggle) {
                groupToggle.checked = wasOn;
            }
        }
    }

    /**
     * Writes the scripts with their names and settings into the parameters, entry by entry (FlyPatchList: a single script is written as it
     * is). Rows set to 'None' are written as empty entries, so the rows (and their numbers) stay as the user arranged them.
     * The group's switch is Swarm's: with byUser (the user picked or edited a script) and a script to run, the script parameter gets a change
     * event, and Swarm turns the group on as it does for any change to one of its parameters. Without it (filling in what the parameters
     * already said, or a row emptied), no event is sent, so the group stays as it was.
     */
    write(byUser = true) {
        this.scriptInput.value = FlyPatchList.join(this.entries.map(e => e.text));
        if (this.nameInput) {
            this.nameInput.value = FlyPatchList.join(this.entries.map(e => e.name));
        }
        if (this.settingsInput) {
            this.settingsInput.value = FlyPatchList.join(this.entries.map(e => e.settings));
        }
        this.written = this.paramState();
        this.remember();
        if (byUser && this.hasScript()) {
            triggerChangeFor(this.scriptInput);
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
        // The record is the only memory of these parameters (they're DoNotSave), so they all come back from it together, or empty.
        for (let key of Object.keys(inputs)) {
            if (inputs[key]) {
                inputs[key].value = record && typeof record[key] == 'string' ? record[key] : '';
            }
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
     * modelClass: what's wrong with the model kind or null, choices: {param: [choices]}}. missing and models are null while it's being checked. Checked once per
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
        let current = { missing: null, models: null, modelClass: null, choices: this.knownChoices[text] || {} };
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
     * HTML for one missing-thing warning: a short label and the name(s) on one line (details in its tooltip), then its button (if any) under it.
     * @param label Eg 'Missing model'.
     * @param name The name(s), as text.
     * @param details Tooltip text with the rest (folder, link, other names), or ''.
     * @param buttonHtml The Install / Download / Manual Download button, or ''.
     */
    missingLineHtml(label, name, details, buttonHtml) {
        return this.warningHtml(`${escapeHtmlNoBr(label)}: <b>${escapeHtmlNoBr(name)}</b>`, details, buttonHtml);
    }

    /** HTML for a warning box: its text (HTML, with an optional tooltip), and a button under it, if any. */
    warningHtml(textHtml, details = '', buttonHtml = '') {
        let html = `<div class="flypatch-box flypatch-edge flypatch-tint flypatch-tone-warn flypatch-tone-text flypatch-stack"><div title="${escapeHtmlNoBr(details)}">${textHtml}</div>`;
        if (buttonHtml) {
            html += `<div>${buttonHtml}</div>`;
        }
        return html + '</div>';
    }

    /**
     * HTML for a script's missing models ([{names, folder, from, download}]): one warning per model, with a Download button (Swarm's model
     * downloader) when the script links the file itself and the user may download models, else a Manual Download button.
     */
    missingModelsHtml(models) {
        let canDownload = permissions.hasPermission('download_models');
        let html = '';
        for (let model of models) {
            let names = model.names || [];
            let details = [];
            if (names.length > 1) {
                details.push(`Or: ${names.slice(1).join(', ')}`);
            }
            if (model.folder) {
                details.push(`Folder: ${model.folder}`);
            }
            if (model.from) {
                details.push(`From: ${model.from}`);
            }
            let button;
            if (model.download && canDownload) {
                let d = model.download;
                button = `<button class="basic-button small-button flypatch-download-model" data-url="${escapeHtmlNoBr(d.url)}" data-type="${escapeHtmlNoBr(d.type)}" data-name="${escapeHtmlNoBr(d.name)}">Download</button>`;
            }
            else {
                button = `<button class="basic-button small-button flypatch-manual-model" data-model="${escapeHtmlNoBr(JSON.stringify(model))}" title="How to download it by hand">Manual Download</button>`;
            }
            html += this.missingLineHtml('Missing model', names[0] || '', details.join('\n'), button);
        }
        return html;
    }

    /** HTML for everything a script needs that isn't there: the right kind of model (modelClass: what's wrong, or null), then nodes (missingNodesHtml), then models (missingModelsHtml). */
    missingHtml(nodes, models, modelClass = null) {
        let html = '';
        if (modelClass) {
            html += this.warningHtml(`${escapeHtmlNoBr(modelClass.charAt(0).toUpperCase() + modelClass.substring(1))}.`);
        }
        return html + (nodes && nodes.length > 0 ? this.missingNodesHtml(nodes) : '') + (models && models.length > 0 ? this.missingModelsHtml(models) : '');
    }

    /** The node pack Swarm can install from a repository URL: one of FlyPatch's trusted packs (TrustedNodePacks.cs), or one that core or another extension registered. Null for any other. */
    installableFor(source) {
        for (let feature of Object.values(comfy_features)) {
            if (feature.url.toLowerCase() == source.toLowerCase()) {
                return feature;
            }
        }
        return null;
    }

    /**
     * HTML for a script's missing nodes ([{node, source}]): one line per node pack, linking the repository the script names for it
     * ('require node ... from'). Packs Swarm can install (see installableFor) get its Install button, if the user may install them. For others,
     * how to install them by hand.
     */
    missingNodesHtml(missing) {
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
        let canInstall = permissions.hasPermission('install_features');
        let html = '';
        for (let source of Object.keys(bySource)) {
            let nodes = bySource[source].join(', ');
            let label = bySource[source].length > 1 ? 'Missing nodes' : 'Missing node';
            let feature = this.installableFor(source);
            let button;
            if (feature && canInstall) {
                // Swarm's installer shows its progress in the element around the button, which it finds by ID.
                button = `<span id="flypatch_install_${this.installButtonCount++}"><button class="basic-button small-button flypatch-install-nodes" data-feature="${escapeHtmlNoBr(feature.id)}" title="Install it with Swarm's installer">Install</button></span>`;
            }
            else {
                button = `<button class="basic-button small-button flypatch-manual-nodes" data-source="${escapeHtmlNoBr(source)}" data-nodes="${escapeHtmlNoBr(nodes)}" data-trusted="${feature ? 'true' : 'false'}" title="How to install it by hand">Manual Download</button>`;
            }
            html += this.missingLineHtml(label, nodes, `From: ${source}`, button);
        }
        if (unknown.length > 0) {
            html += this.missingLineHtml(unknown.length > 1 ? 'Missing nodes' : 'Missing node', unknown.join(', '), 'Install the node pack that provides it, eg with ComfyUI-Manager in the Comfy Workflow tab.', '');
        }
        return html;
    }

    /** Makes the Install buttons (Swarm's node installer) and Download buttons from missingHtml inside an element work. onDownloaded is called once a model is downloaded. */
    bindInstallButtons(root, onDownloaded) {
        for (let button of root.querySelectorAll('.flypatch-install-nodes')) {
            button.addEventListener('click', e => {
                e.stopPropagation();
                installFeatureById(button.dataset.feature, button.parentElement.id);
            });
        }
        for (let button of root.querySelectorAll('.flypatch-download-model')) {
            button.addEventListener('click', e => {
                e.stopPropagation();
                this.downloadModel(button, onDownloaded);
            });
        }
        for (let button of root.querySelectorAll('.flypatch-manual-nodes')) {
            button.addEventListener('click', e => {
                e.stopPropagation();
                flyPatchManualDialog.showNodePack(button.dataset.source, button.dataset.nodes, button.dataset.trusted == 'true');
            });
        }
        for (let button of root.querySelectorAll('.flypatch-manual-model')) {
            button.addEventListener('click', e => {
                e.stopPropagation();
                flyPatchManualDialog.showModel(JSON.parse(button.dataset.model));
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
        return description ? `<div>${escapeHtmlNoBr(description)}</div>` : '';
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
        // With several scripts, each sits in its own box with an accent edge, so it's clear where one ends; a single script stays plain.
        let html = `<div class="flypatch-script-row flypatch-stack${several ? ' flypatch-box flypatch-edge flypatch-tone-accent' : ''}" data-index="${i}">`;
        // Made by Swarm's own parameter builder, as a dropdown parameter would be.
        let control = getHtmlForParam({ id: id, name: label, description: description, type: 'dropdown', values: values, value_names: labels, default: current,
            feature_flag: null, toggleable: false, no_popover: false }, '');
        html += control.html;
        if (control.runnable) {
            this.rowRunnables.push(control.runnable);
        }
        if (hasScript) {
            html += this.descriptionHtml(entry);
        }
        let notes = hasScript ? this.notes(entry).map(n => n.text) : [];
        if (notes.length > 0) {
            html += `<div class="flypatch-muted">${escapeHtmlNoBr(notes.join(' · '))}</div>`;
        }
        if (hasScript) {
            let needs = this.requirementsFor(entry.text);
            let missingHtml = this.missingHtml(needs.missing, needs.models, needs.modelClass);
            if (missingHtml) {
                html += `<div class="flypatch-muted flypatch-stack">${missingHtml}</div>`;
            }
        }
        html += `<div class="flypatch-row"><button class="basic-button flypatch-grow flypatch-script-edit">Edit Script</button>`;
        if (several) {
            // Grayed out at the ends, where there's nowhere to move.
            let first = i == 0 ? ' disabled' : '';
            let last = i == this.entries.length - 1 ? ' disabled' : '';
            html += `<button class="basic-button small-button flypatch-script-move" data-move="-1" title="Move this script up: it runs earlier"${first}>&#x25B2;</button>`;
            html += `<button class="basic-button small-button flypatch-script-move" data-move="1" title="Move this script down: it runs later"${last}>&#x25BC;</button>`;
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
        this.rowRunnables = [];
        for (let i = 0; i < this.entries.length; i++) {
            html += this.rowHtml(i);
        }
        this.shownPromptScripts = this.promptScriptsInput ? this.promptScriptsInput.value : '';
        let carried = this.carriedPromptScripts();
        if (carried.length > 0) {
            let labels = carried.map(name => this.savedNames && !this.savedNames.includes(name) ? `${name} (not saved here)` : name);
            html += `<div class="flypatch-muted flypatch-stack"><div>Prompt tags use the copies kept in these parameters: ${escapeHtmlNoBr(labels.join(', '))}</div>`
                + `<button class="basic-button small-button flypatch-prompt-scripts-clear" title="Forget the kept copies, so prompt tags use the saved scripts">Use saved scripts</button></div>`;
        }
        // Small and to the side, so it isn't mistaken for a script's Edit Script button.
        html += `<div><button class="basic-button small-button flypatch-script-add" title="Add another script, which runs after the ones above">+ Add script</button></div>`;
        this.root.innerHTML = html;
        // Swarm's setup for the dropdowns it made (eg sizing them to their text).
        for (let runnable of this.rowRunnables) {
            runnable();
        }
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
                // Without a change event, which would make Swarm turn the group on.
                this.promptScriptsInput.value = '';
                this.remember();
                this.render();
            });
        }
    }
}

flyPatchHelper = new FlyPatchHelper();
