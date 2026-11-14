/** The "Diff workflow" dialog: compares a workflow edited in ComfyUI with Swarm's, and offers the generated patch. */
class FlyPatchDiffDialog {
    /** @param editor The FlyPatchEditor the dialog belongs to. */
    constructor(editor) {
        this.editor = editor;
        /** The latest server response, or null. */
        this.result = null;
        /** Sequence number of the latest request (older responses are ignored). */
        this.seq = 0;
        let html = `
        <div class="flypatch-diff-overlay" style="display: none;">
            <div class="flypatch-diff-panel" role="dialog" aria-label="Diff workflow">
                <div class="flypatch-diff-head">
                    <span class="flypatch-diff-title">Diff workflow</span>
                    <span class="flypatch-spacer"></span>
                    <button class="flypatch-diff-x" title="Close (Esc)">&times;</button>
                </div>
                <div class="flypatch-diff-intro">Turns changes you make to a workflow in ComfyUI into a patch: it compares your workflow with the one Swarm builds for the current Generate settings.</div>
                <ol class="flypatch-diff-steps">
                    <li class="flypatch-diff-step fp-step-send">
                        <div><b>Send Swarm's workflow to ComfyUI.</b> It's the one the current Generate settings build, without your patch.</div>
                        <button class="basic-button flypatch-diff-send-button" title="Load Swarm's workflow (without the patch) into the Comfy Workflow tab and switch there">Send to ComfyUI</button>
                    </li>
                    <li class="flypatch-diff-step">
                        <div><b>Change it in the Comfy Workflow tab.</b> Leave the Generate settings as they are, so both workflows start from the same settings.</div>
                    </li>
                    <li class="flypatch-diff-step fp-step-import flypatch-diff-drop">
                        <div><b>Come back and import it</b> (the editor reopens here). Or drop a saved workflow <code>.json</code> here.</div>
                        <button class="basic-button flypatch-diff-comfy-button" title="Use the workflow open in the Comfy Workflow tab">From Comfy tab</button>
                        <button class="basic-button flypatch-diff-file-button">Choose file...</button>
                        <input type="file" class="flypatch-diff-file" accept=".json,application/json" style="display: none;">
                    </li>
                </ol>
                <div class="flypatch-diff-result"></div>
                <div class="flypatch-diff-actions">
                    <button class="basic-button flypatch-diff-replace" disabled title="Replace the whole script with the generated patch">Replace script</button>
                    <button class="basic-button flypatch-diff-insert" disabled title="Add the generated patch to your script">Insert at cursor</button>
                    <span class="flypatch-spacer"></span>
                    <button class="basic-button flypatch-diff-cancel">Cancel</button>
                </div>
            </div>
        </div>`;
        let holder = document.createElement('div');
        holder.innerHTML = html;
        this.overlay = holder.firstElementChild;
        editor.modal.querySelector('.flypatch-modal-content').appendChild(this.overlay);
        let q = sel => this.overlay.querySelector(sel);
        this.drop = q('.flypatch-diff-drop');
        this.fileInput = q('.flypatch-diff-file');
        this.resultElem = q('.flypatch-diff-result');
        this.replaceButton = q('.flypatch-diff-replace');
        this.insertButton = q('.flypatch-diff-insert');
        q('.flypatch-diff-x').addEventListener('click', () => this.close());
        q('.flypatch-diff-cancel').addEventListener('click', () => this.close());
        q('.flypatch-diff-file-button').addEventListener('click', () => this.fileInput.click());
        q('.flypatch-diff-comfy-button').addEventListener('click', () => this.fromComfyTab());
        q('.flypatch-diff-send-button').addEventListener('click', () => {
            // The editor reopens this dialog at step 3 when it comes back (see FlyPatchEditor.open).
            this.awaitingReturn = true;
            this.editor.sendToComfy(false);
        });
        this.fileInput.addEventListener('change', () => {
            if (this.fileInput.files.length > 0) {
                this.readFile(this.fileInput.files[0]);
            }
            this.fileInput.value = '';
        });
        this.replaceButton.addEventListener('click', () => this.accept(true));
        this.insertButton.addEventListener('click', () => this.accept(false));
        for (let eventName of ['dragenter', 'dragover']) {
            this.overlay.addEventListener(eventName, e => {
                e.preventDefault();
                this.drop.classList.add('fp-drag');
            });
        }
        this.overlay.addEventListener('dragleave', e => {
            if (!this.overlay.contains(e.relatedTarget)) {
                this.drop.classList.remove('fp-drag');
            }
        });
        this.overlay.addEventListener('drop', e => {
            e.preventDefault();
            this.drop.classList.remove('fp-drag');
            if (e.dataTransfer.files.length > 0) {
                this.readFile(e.dataTransfer.files[0]);
            }
        });
        this.overlay.addEventListener('keydown', e => {
            if (e.key == 'Escape') {
                e.preventDefault();
                e.stopPropagation();
                this.close();
            }
        });
        this.resultElem.addEventListener('change', e => {
            if (e.target.matches('.flypatch-diff-param')) {
                this.renderCode();
            }
        });
    }

    /** True while the dialog is shown. */
    isOpen() {
        return this.overlay.style.display != 'none';
    }

    /** Shows the dialog, empty. */
    open() {
        this.result = null;
        this.resultElem.innerHTML = '';
        this.setButtons(false);
        this.overlay.style.display = '';
        // Back from step 2: point at step 3.
        let returning = !!this.awaitingReturn;
        this.awaitingReturn = false;
        this.overlay.querySelector('.fp-step-import').classList.toggle('fp-step-next', returning);
        this.overlay.querySelector(returning ? '.flypatch-diff-comfy-button' : '.flypatch-diff-send-button').focus();
    }

    /** Hides the dialog. */
    close() {
        this.seq++;
        this.overlay.style.display = 'none';
        this.editor.textarea.focus();
    }

    /** Enables or disables the accept buttons. */
    setButtons(enabled) {
        this.replaceButton.disabled = !enabled;
        this.insertButton.disabled = !enabled;
    }

    /** Shows a status or error line in place of the result. */
    showStatus(text, isError = false) {
        this.result = null;
        this.setButtons(false);
        this.resultElem.innerHTML = `<div class="flypatch-diff-status${isError ? ' fp-error' : ''}">${escapeHtml(text)}</div>`;
    }

    /** Reads a dropped or chosen file and compares it. */
    async readFile(file) {
        try {
            this.compare(await file.text(), file.name);
        }
        catch (e) {
            this.showStatus(`Couldn't read ${file.name}: ${e}`, true);
        }
    }

    /** Takes the workflow open in Swarm's Comfy Workflow tab, in API format (ComfyUI converts it itself). */
    async fromComfyTab() {
        let app = null;
        try {
            let frame = typeof comfyFrame == 'function' ? comfyFrame() : null;
            app = frame && frame.contentWindow ? frame.contentWindow.app : null;
        }
        catch (e) {
            app = null;
        }
        if (!app || !app.graphToPrompt) {
            this.showStatus('The Comfy Workflow tab isn\'t loaded yet. Open it once (and load or import your workflow there), then try again.', true);
            return;
        }
        try {
            let prompt = await app.graphToPrompt();
            this.compare(JSON.stringify(prompt.output), 'the Comfy tab');
        }
        catch (e) {
            this.showStatus(`Couldn't read the Comfy tab's workflow: ${e}`, true);
        }
    }

    /**
     * Sends the workflow text and the current generate parameters to the server for comparison.
     * @param retried True when re-sending after the server asked for the full input (see FlyPatchEditor.prepareUpload).
     */
    compare(workflowText, sourceName, retried = false) {
        let input;
        try {
            input = getGenInput();
        }
        catch (e) {
            this.showStatus(`Couldn't read the generate parameters: ${e}`, true);
            return;
        }
        let seq = ++this.seq;
        this.overlay.querySelector('.fp-step-import').classList.remove('fp-step-next');
        this.showStatus(`Comparing ${sourceName} with Swarm's workflow...`);
        let upload = this.editor.prepareUpload(input, retried);
        let request = { input: upload.input, new_fingerprints: upload.newFingerprints, workflow: workflowText, names: this.editor.autocomplete.scriptVariables() };
        genericRequest('FlyPatchDiffWorkflow', request, data => {
            if (seq != this.seq) {
                return;
            }
            if (data.need_full) {
                this.editor.sentFingerprints.clear();
                if (!retried) {
                    this.compare(workflowText, sourceName, true);
                }
                return;
            }
            for (let fingerprint of Object.values(upload.newFingerprints)) {
                this.editor.sentFingerprints.add(fingerprint);
            }
            this.result = data;
            this.result.source = sourceName;
            this.render();
        }, 0, e => {
            if (seq == this.seq) {
                this.showStatus(`${e}`, true);
            }
        });
    }

    /** Lists items as compact HTML, at most some, with a "+N more" line. */
    listHtml(items, max = 8) {
        let html = items.slice(0, max).map(i => `<li>${escapeHtml(i)}</li>`).join('');
        if (items.length > max) {
            html += `<li class="flypatch-diff-more">+${items.length - max} more</li>`;
        }
        return `<ul class="flypatch-diff-list">${html}</ul>`;
    }

    /** Counts repeated names, eg ['A', 'A', 'B'] becomes ['A ×2', 'B']. */
    countNames(names) {
        let counts = {};
        for (let name of names) {
            counts[name] = (counts[name] || 0) + 1;
        }
        let result = [];
        for (let name of Object.keys(counts)) {
            result.push(counts[name] > 1 ? `${name} ×${counts[name]}` : name);
        }
        return result;
    }

    /** Shows the comparison result: how well it matched, whether the patch reproduces the file, notes, Swarm-parameter values, and the code. */
    render() {
        let data = this.result;
        let matched = data.matched_by_id + data.matched_by_structure;
        let html = `<div class="flypatch-diff-summary">`;
        let how = data.matched_by_structure > 0 ? ` (${data.matched_by_id} by ID, ${data.matched_by_structure} by their links)` : '';
        html += `<div><b>${matched}</b> of ${data.original_count} Swarm nodes matched${how}, from ${escapeHtml(data.source)}${data.format == 'ui' ? ' (saved workflow, converted)' : ''}.</div>`;
        if (data.new_nodes.length > 0) {
            html += `<div class="fp-diff-new">New: ${escapeHtml(this.countNames(data.new_nodes).join(', '))}</div>`;
        }
        if (data.removed_nodes.length > 0) {
            html += `<div class="fp-diff-removed">Removed: ${escapeHtml(this.countNames(data.removed_nodes).join(', '))}</div>`;
        }
        html += '</div>';
        if (data.verify_error) {
            html += `<div class="flypatch-diff-verify fp-error">The generated patch fails: ${escapeHtml(data.verify_error)}</div>`;
        }
        else if (data.remaining && data.remaining.length == 0) {
            // All good: keep it short (only problems need explaining). Nothing to say when there's nothing to patch.
            if (data.statements.length > 0) {
                html += `<div class="flypatch-diff-verify fp-ok">✓ The patch works.</div>`;
            }
        }
        else if (data.remaining) {
            html += `<div class="flypatch-diff-verify fp-warn">Checked: ${data.remaining.length}${data.remaining.length >= 20 ? '+' : ''} difference${data.remaining.length == 1 ? '' : 's'} the patch doesn't cover:</div>${this.listHtml(data.remaining)}`;
        }
        if (data.notes.length > 0) {
            html += `<div class="flypatch-diff-notes">Notes:</div>${this.listHtml(data.notes)}`;
        }
        if (data.params.length > 0) {
            html += `<div class="flypatch-diff-params"><div title="These values come from Swarm parameters, so they're left out of the patch and keep following your Generate settings. Tick one to fix it in the patch instead.">Include Swarm parameters in the patch:</div>`;
            for (let i = 0; i < data.params.length; i++) {
                let p = data.params[i];
                html += `<label class="flypatch-diff-param-row"><input type="checkbox" class="flypatch-diff-param" data-index="${i}"> <span class="flypatch-diff-param-name">${escapeHtml(p.node)}.${escapeHtml(p.input)}</span> <span class="flypatch-diff-param-from">(${escapeHtml(p.param)})</span> ${escapeHtml(p.from)} → ${escapeHtml(p.to)}</label>`;
            }
            html += '</div>';
        }
        html += '<pre class="flypatch-diff-code"></pre>';
        this.resultElem.innerHTML = html;
        this.renderCode();
    }

    /** The patch text: the generated statements plus any ticked Swarm-parameter values. */
    script() {
        if (!this.result) {
            return '';
        }
        let statements = this.result.statements.slice();
        for (let box of this.resultElem.querySelectorAll('.flypatch-diff-param:checked')) {
            statements.push(this.result.params[parseInt(box.dataset.index)].code);
        }
        return statements.join('\n');
    }

    /** Shows the patch text (or a "no differences" note) and enables the buttons when there is something to use. */
    renderCode() {
        let code = this.resultElem.querySelector('.flypatch-diff-code');
        let text = this.script();
        if (text.length == 0) {
            code.classList.add('fp-empty');
            code.textContent = 'No differences to patch.';
        }
        else {
            code.classList.remove('fp-empty');
            code.innerHTML = flyPatchSyntax.toHtml(text);
        }
        this.setButtons(text.length > 0);
    }

    /** Puts the patch into the editor (replacing the script, or as a new top-level block at the cursor), then refreshes the preview. */
    accept(replace) {
        let text = this.script();
        if (text.length == 0) {
            return;
        }
        this.close();
        let editor = this.editor;
        if (replace) {
            let ta = editor.textarea;
            ta.focus();
            ta.setSelectionRange(0, ta.value.length);
            // Inserted as an edit, so Ctrl+Z brings the old script back.
            editor.codeKeys.insertText(text + '\n');
            ta.setSelectionRange(0, 0);
            ta.scrollTop = 0;
        }
        else {
            editor.insertSnippet(text);
        }
        editor.runPreview();
    }
}
