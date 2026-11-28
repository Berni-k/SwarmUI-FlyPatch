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
        <div class="flypatch-overlay" style="display: none;">
            <div class="flypatch-panel flypatch-dialog" role="dialog" aria-label="Diff workflow">
                ${FlyPatchPopup.dialogHeadHtml('Diff workflow')}
                <div class="flypatch-dialog-body flypatch-stack">
                    <p class="flypatch-muted">Turns changes you make to a workflow in ComfyUI into a patch: it compares your workflow with the one Swarm builds for the current Generate settings.</p>
                    <ol>
                        <li class="flypatch-box flypatch-stack">
                            <div><b>Send Swarm's workflow to ComfyUI.</b> It's the one the current Generate settings build, without your patch.</div>
                            <div class="flypatch-row"><button class="basic-button flypatch-diff-send-button" title="Load Swarm's workflow (without the patch) into the Comfy Workflow tab and switch there">Send to ComfyUI</button></div>
                        </li>
                        <li class="flypatch-box">
                            <b>Change it in the Comfy Workflow tab.</b> Leave the Generate settings as they are, so both workflows start from the same settings.
                        </li>
                        <li class="flypatch-box flypatch-stack flypatch-step-import flypatch-diff-drop">
                            <div><b>Come back and import it</b> (the editor reopens here). Or drop a saved workflow <code>.json</code> here.</div>
                            <div class="flypatch-row">
                                <button class="basic-button flypatch-diff-comfy-button" title="Use the workflow open in the Comfy Workflow tab">From Comfy tab</button>
                                <button class="basic-button flypatch-diff-file-button">Choose file...</button>
                                <input type="file" class="flypatch-diff-file" accept=".json,application/json" style="display: none;">
                            </div>
                        </li>
                    </ol>
                    <div class="flypatch-stack flypatch-diff-result"></div>
                </div>
                <div class="flypatch-row flypatch-bar flypatch-bar-footer">
                    <button class="basic-button flypatch-diff-replace" disabled title="Replace the whole script with the generated patch">Replace script</button>
                    <button class="basic-button flypatch-diff-insert" disabled title="Add the generated patch to your script">Insert at cursor</button>
                    <span class="flypatch-grow"></span>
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
        q('.flypatch-dialog-x').addEventListener('click', () => this.close());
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
                this.drop.classList.add('flypatch-drag');
            });
        }
        this.overlay.addEventListener('dragleave', e => {
            if (!this.overlay.contains(e.relatedTarget)) {
                this.drop.classList.remove('flypatch-drag');
            }
        });
        this.overlay.addEventListener('drop', e => {
            e.preventDefault();
            this.drop.classList.remove('flypatch-drag');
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
        this.overlay.querySelector('.flypatch-step-import').classList.toggle('flypatch-step-next', returning);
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
        this.resultElem.innerHTML = `<div class="flypatch-muted${isError ? ' flypatch-tone-error flypatch-tone-text' : ''}">${escapeHtml(text)}</div>`;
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

    /** Takes the workflow open in Swarm's Comfy Workflow tab, in API format (ComfyUI converts it itself), with Swarm's own comfyGetPrompt. */
    fromComfyTab() {
        try {
            // Throws while the tab has never been opened, or is still loading.
            comfyGetPrompt(prompt => this.compare(JSON.stringify(prompt), 'the Comfy tab'));
        }
        catch (e) {
            this.showStatus('The Comfy Workflow tab isn\'t loaded yet. Open it once (and load or import your workflow there), then try again.', true);
        }
    }

    /**
     * Sends the workflow text and the current generate parameters to the server for comparison.
     * The real input goes along, images included, so embedded images match the ones in the compared workflow.
     */
    compare(workflowText, sourceName) {
        let input;
        try {
            input = getGenInput();
        }
        catch (e) {
            this.showStatus(`Couldn't read the generate parameters: ${e}`, true);
            return;
        }
        let seq = ++this.seq;
        this.overlay.querySelector('.flypatch-step-import').classList.remove('flypatch-step-next');
        this.showStatus(`Comparing ${sourceName} with Swarm's workflow...`);
        let request = { input: input, workflow: workflowText, names: this.editor.autocomplete.scriptVariables() };
        genericRequest('FlyPatchDiffWorkflow', request, data => {
            if (seq != this.seq) {
                return;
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
            html += `<li>+${items.length - max} more</li>`;
        }
        return `<ul class="flypatch-muted">${html}</ul>`;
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
        let html = `<div class="flypatch-stack">`;
        let how = data.matched_by_structure > 0 ? ` (${data.matched_by_id} by ID, ${data.matched_by_structure} by their links)` : '';
        html += `<div><b>${matched}</b> of ${data.original_count} Swarm nodes matched${how}, from ${escapeHtml(data.source)}${data.format == 'ui' ? ' (saved workflow, converted)' : ''}.</div>`;
        if (data.new_nodes.length > 0) {
            html += `<div class="flypatch-tone-ok flypatch-tone-text">New: ${escapeHtml(this.countNames(data.new_nodes).join(', '))}</div>`;
        }
        if (data.removed_nodes.length > 0) {
            html += `<div class="flypatch-tone-error flypatch-tone-text">Removed: ${escapeHtml(this.countNames(data.removed_nodes).join(', '))}</div>`;
        }
        html += '</div>';
        if (data.verify_error) {
            html += `<div class="flypatch-tone-error flypatch-tone-text">The generated patch fails: ${escapeHtml(data.verify_error)}</div>`;
        }
        else if (data.remaining && data.remaining.length == 0) {
            // All good: keep it short (only problems need explaining). Nothing to say when there's nothing to patch.
            if (data.statements.length > 0) {
                html += `<div class="flypatch-tone-ok flypatch-tone-text">✓ Patch verified.</div>`;
            }
        }
        else if (data.remaining) {
            html += `<div class="flypatch-tone-warn flypatch-tone-text">Checked: ${data.remaining.length}${data.remaining.length >= 20 ? '+' : ''} difference${data.remaining.length == 1 ? '' : 's'} the patch doesn't cover:</div>${this.listHtml(data.remaining)}`;
        }
        if (data.notes.length > 0) {
            html += `<div class="flypatch-muted">Notes:</div>${this.listHtml(data.notes)}`;
        }
        if (data.params.length > 0) {
            html += `<div class="flypatch-stack"><div class="flypatch-muted" title="These values come from Swarm parameters, so they're left out of the patch and keep following your Generate settings. Tick one to fix it in the patch instead.">Include Swarm parameters in the patch:</div>`;
            for (let i = 0; i < data.params.length; i++) {
                let p = data.params[i];
                html += `<div><label><input type="checkbox" class="flypatch-diff-param" data-index="${i}"> <span class="flypatch-mono">${escapeHtml(p.node)}.${escapeHtml(p.input)}</span> <span class="flypatch-muted">(${escapeHtml(p.param)})</span> ${escapeHtml(p.from)} → ${escapeHtml(p.to)}</label></div>`;
            }
            html += '</div>';
        }
        html += '<pre class="flypatch-code flypatch-diff-code"></pre>';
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
            code.classList.add('flypatch-empty');
            code.textContent = 'No differences to patch.';
        }
        else {
            code.classList.remove('flypatch-empty');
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
