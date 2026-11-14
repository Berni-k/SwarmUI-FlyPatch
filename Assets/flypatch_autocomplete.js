/** Context-aware autocomplete popup for the FlyPatch editor textarea. */
class FlyPatchAutocomplete {
    /**
     * @param textarea The editor textarea (expected to be monospace with wrap="off").
     * @param host Positioned element the popup is placed in (the textarea's highlight wrapper).
     * @param getClasses Function returning the node class info map (from FlyPatchNodeInfo), or null.
     * @param getWorkflowClasses Function returning {class: node count} for the workflow being previewed, or null if there's none yet.
     */
    constructor(textarea, host, getClasses, getWorkflowClasses = () => null) {
        /** The editor textarea. */
        this.textarea = textarea;
        /** Element that holds the popup. */
        this.host = host;
        /** Returns the node class info map, or null. */
        this.getClasses = getClasses;
        /** Returns the classes in the previewed workflow with their node counts, or null. */
        this.getWorkflowClasses = getWorkflowClasses;
        /** The popup element. */
        this.popup = createDiv(null, 'flypatch-ac-popup');
        this.popup.style.display = 'none';
        /** The scrolling suggestion list. */
        this.list = createDiv(null, 'flypatch-ac-list');
        /** The description of the highlighted suggestion. */
        this.docElem = createDiv(null, 'flypatch-ac-doc');
        this.popup.appendChild(this.list);
        this.popup.appendChild(this.docElem);
        host.appendChild(this.popup);
        /** Current suggestions: {label, detail, insert, doc}, where doc is optional text or a function returning text. */
        this.items = [];
        /** Index of the highlighted suggestion. */
        this.selected = 0;
        /** Start of the text range a suggestion replaces. */
        this.replaceStart = 0;
        /** Max suggestions shown. */
        this.maxItems = 80;
        textarea.addEventListener('keydown', e => this.onKeyDown(e));
        textarea.addEventListener('input', () => this.trigger(false));
        textarea.addEventListener('blur', () => setTimeout(() => this.close(), 150));
        textarea.addEventListener('click', () => this.close());
        textarea.addEventListener('scroll', () => this.close());
        this.popup.addEventListener('mousedown', e => {
            let item = e.target.closest('.flypatch-ac-item');
            if (item) {
                e.preventDefault();
                this.selected = parseInt(item.dataset.index);
                this.accept();
            }
        });
    }

    /** Returns true if the popup is showing. */
    isOpen() {
        return this.popup.style.display != 'none';
    }

    /** Hides the popup. */
    close() {
        this.popup.style.display = 'none';
        this.items = [];
    }

    /** Handles navigation keys while open, and ctrl+space to open. */
    onKeyDown(e) {
        if (e.key == ' ' && e.ctrlKey) {
            e.preventDefault();
            this.trigger(true);
            return;
        }
        if (!this.isOpen()) {
            return;
        }
        if (e.key == 'ArrowDown' || e.key == 'ArrowUp') {
            e.preventDefault();
            let count = this.items.length;
            this.selected = (this.selected + (e.key == 'ArrowDown' ? 1 : count - 1)) % count;
            this.render();
        }
        else if (e.key == 'Enter' || e.key == 'Tab') {
            e.preventDefault();
            this.accept();
        }
        else if (e.key == 'Escape') {
            e.preventDefault();
            e.stopPropagation();
            this.close();
        }
    }

    /** Inserts the highlighted suggestion. */
    accept() {
        let item = this.items[this.selected];
        if (!item) {
            this.close();
            return;
        }
        let ta = this.textarea;
        let insert = item.insert;
        let end = ta.selectionStart;
        if (item.quote) {
            // A string value: close the string, replacing what's left of a string the caret was inside (up to its closing quote).
            let rest = ta.value.substring(end).match(new RegExp(`^[^${item.quote}\\\\\\n,{}()\\[\\]]*${item.quote}`));
            if (rest) {
                end += rest[0].length;
            }
            insert += item.quote;
        }
        ta.focus();
        ta.setSelectionRange(this.replaceStart, end);
        if (!document.execCommand('insertText', false, insert)) {
            ta.setRangeText(insert, this.replaceStart, ta.selectionEnd, 'end');
            ta.dispatchEvent(new Event('input'));
        }
        this.close();
    }

    /** Recomputes suggestions for the caret position and shows or hides the popup. */
    trigger(manual) {
        let ta = this.textarea;
        if (ta.selectionStart != ta.selectionEnd) {
            this.close();
            return;
        }
        let result = this.computeSuggestions(ta.value, ta.selectionStart, manual);
        if (!result || result.items.length == 0) {
            this.close();
            return;
        }
        this.items = result.items.slice(0, this.maxItems);
        this.replaceStart = result.start;
        this.selected = 0;
        this.render();
        this.position();
    }

    /** Draws the suggestion list, plus the description of the highlighted suggestion (if it has one). */
    render() {
        let html = '';
        for (let i = 0; i < this.items.length; i++) {
            let item = this.items[i];
            html += `<div class="flypatch-ac-item${i == this.selected ? ' flypatch-ac-selected' : ''}" data-index="${i}"><span class="flypatch-ac-label">${escapeHtmlNoBr(item.label)}</span><span class="flypatch-ac-detail">${escapeHtmlNoBr(item.detail || '')}</span></div>`;
        }
        this.list.innerHTML = html;
        this.popup.style.display = 'block';
        let selectedElem = this.list.querySelector('.flypatch-ac-selected');
        if (selectedElem) {
            selectedElem.scrollIntoView({ block: 'nearest' });
        }
        let item = this.items[this.selected];
        let doc = item ? (typeof item.doc == 'function' ? item.doc() : item.doc) : null;
        this.docElem.textContent = doc || '';
        this.docElem.style.display = doc ? '' : 'none';
    }

    /** Places the popup under the caret (assumes a monospace, non-wrapping textarea). */
    position() {
        let ta = this.textarea;
        let style = window.getComputedStyle(ta);
        let before = ta.value.substring(0, this.replaceStart);
        let lines = before.split('\n');
        let col = lines[lines.length - 1].replaceAll('\t', '    ').length;
        if (!this.charWidth || this.charFont != style.font) {
            let canvas = document.createElement('canvas');
            let ctx = canvas.getContext('2d');
            ctx.font = `${style.fontSize} ${style.fontFamily}`;
            this.charWidth = ctx.measureText('MMMMMMMMMM').width / 10;
            this.charFont = style.font;
        }
        let lineHeight = parseFloat(style.lineHeight) || parseFloat(style.fontSize) * 1.4;
        let x = ta.offsetLeft + parseFloat(style.paddingLeft) + parseFloat(style.borderLeftWidth) + col * this.charWidth - ta.scrollLeft;
        let y = ta.offsetTop + parseFloat(style.paddingTop) + parseFloat(style.borderTopWidth) + lines.length * lineHeight - ta.scrollTop;
        let maxX = this.host.clientWidth - 320;
        this.popup.style.left = `${Math.max(0, Math.min(x, maxX))}px`;
        this.popup.style.top = `${y + 2}px`;
    }

    /** Scans for node-literal braces around the end of the given text. Returns {className, inner} for the innermost unclosed '{', or null. */
    findOpenBrace(before) {
        let tokens = flyPatchSyntax.tokenize(before);
        let stack = [];
        for (let i = 0; i < tokens.length; i++) {
            let t = tokens[i];
            if (t.type == 'punct' && (t.text == '{' || t.text == '(' || t.text == '[')) {
                stack.push(i);
            }
            else if (t.type == 'punct' && (t.text == '}' || t.text == ')' || t.text == ']')) {
                stack.pop();
            }
        }
        if (stack.length == 0 || tokens[stack[stack.length - 1]].text != '{') {
            return null;
        }
        let braceIndex = stack[stack.length - 1];
        let className = this.classBefore(tokens, braceIndex);
        let inner = tokens.slice(braceIndex + 1);
        return { className: className, inner: inner };
    }

    /** Finds the class name of the node literal or selector that ends right before the given token index. */
    classBefore(tokens, index) {
        let depth = 0;
        for (let i = index - 1; i >= 0; i--) {
            let t = tokens[i];
            if (t.type == 'space' || t.type == 'comment') {
                continue;
            }
            if (t.text == ')' || t.text == ']') {
                depth++;
                continue;
            }
            if (t.text == '(' || t.text == '[') {
                depth--;
                continue;
            }
            if (depth > 0 || t.text == '?') {
                continue;
            }
            if (t.type == 'class' || t.type == 'ident') {
                return this.resolveClass(t.text);
            }
            if (t.type == 'string') {
                return t.text.substring(1, t.text.length - 1);
            }
            return null;
        }
        return null;
    }

    /** Resolves a name to a node class: a class name itself, or a variable assigned from a node literal / selector, or a 'for' loop variable. */
    resolveClass(name) {
        let classes = this.getClasses() || {};
        if (classes[name]) {
            return name;
        }
        let text = this.textarea.value;
        let escaped = name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
        let assign = new RegExp(`^[ \\t]*${escaped}[ \\t]*=[ \\t]*(?:new[ \\t]+)?(?:"([^"\\n]+)"|([A-Za-z_]\\w*))`, 'm').exec(text);
        if (assign) {
            let candidate = assign[1] || assign[2];
            if (classes[candidate]) {
                return candidate;
            }
        }
        let loop = new RegExp(`^[ \\t]*for[ \\t]+${escaped}[ \\t]+in[ \\t]+(?:"([^"\\n]+)"|([A-Za-z_]\\w*))`, 'm').exec(text);
        if (loop) {
            let candidate = loop[1] || loop[2];
            if (classes[candidate]) {
                return candidate;
            }
        }
        return null;
    }

    /** Returns the patch's variable names (assignments, params and loop variables). */
    scriptVariables() {
        let names = new Set();
        let regex = /^[ \t]*(?:for[ \t]+|param[ \t]+)?([A-Za-z_]\w*)[ \t]*(?:=(?!=)|[ \t]in[ \t])/gm;
        let match;
        while ((match = regex.exec(this.textarea.value)) != null) {
            if (!flyPatchSyntax.statementKeywords.includes(match[1])) {
                names.add(match[1]);
            }
        }
        return [...names];
    }

    /** Filters and ranks candidates by a typed prefix (prefix matches first, then substring matches). */
    rank(candidates, typed) {
        let lower = typed.toLowerCase();
        let starts = [];
        let contains = [];
        for (let c of candidates) {
            let label = c.label.toLowerCase();
            if (label == lower && typed.length > 0) {
                continue;
            }
            if (label.startsWith(lower)) {
                starts.push(c);
            }
            else if (lower.length > 0 && label.includes(lower)) {
                contains.push(c);
            }
        }
        return starts.concat(contains);
    }

    /** Describes a node input from node info: type, required or optional, default, and the first few dropdown choices. */
    inputDoc(input) {
        let parts = [`${input[0]}: ${input[1]}`, input[2] ? 'required' : 'optional'];
        if (input.length > 4 && input[4] != null) {
            parts.push(`default ${JSON.stringify(input[4])}`);
        }
        let text = parts.join(', ');
        let options = input[3];
        if (options && options.length > 0) {
            let shown = options.slice(0, 6).map(o => JSON.stringify(o)).join(', ');
            text += `\nchoices: ${shown}${options.length > 6 ? `, ... (${options.length} total)` : ''}`;
            if (/_name$|ckpt|lora|vae|model/i.test(input[0])) {
                text += '\ntip: model("partial name") finds the right file';
            }
        }
        return text;
    }

    /** Describes a node class from node info as a signature: required inputs, then outputs. */
    classDoc(name) {
        let info = (this.getClasses() || {})[name];
        if (!info) {
            return null;
        }
        let required = info.i.filter(i => i[2]).map(i => `${i[0]}: ${i[1]}`);
        let optional = info.i.filter(i => !i[2]).map(i => i[0]);
        let outputs = info.o.map(o => o[0] == o[1] ? o[1] : `${o[0]} (${o[1]})`);
        let text = `new ${name} { ${required.join(', ')} }`;
        if (optional.length > 0) {
            text += `\noptional: ${optional.join(', ')}`;
        }
        text += `\n-> ${outputs.length > 0 ? outputs.join(', ') : 'no outputs'}`;
        if (info.c) {
            text += `\ncategory: ${info.c}`;
        }
        return text;
    }

    /** Quotes a class name if it isn't a plain identifier. */
    classInsertText(name) {
        return /^[A-Za-z_]\w*$/.test(name) ? name : `"${name}"`;
    }

    /** Works out what to suggest at the given caret position. Returns {start, items} or null. */
    computeSuggestions(text, pos, manual) {
        let classes = this.getClasses() || {};
        let before = text.substring(0, pos);
        let lineBefore = before.substring(before.lastIndexOf('\n') + 1);
        let lineTokens = flyPatchSyntax.tokenize(lineBefore);
        let lastToken = lineTokens.length > 0 ? lineTokens[lineTokens.length - 1] : null;
        if (lastToken && lastToken.type == 'comment') {
            return null;
        }
        // Inside a string: dropdown values of the enclosing input
        if (lastToken && (lastToken.text[0] == '"' || lastToken.text[0] == "'") && this.isUnterminated(lastToken.text)) {
            return this.stringSuggestions(before, lastToken, pos);
        }
        let match = lineBefore.match(/^\s*on\s+(\w*)$/);
        if (match) {
            let items = flyPatchSyntax.hooks.map(h => ({ label: h, detail: flyPatchSyntax.hookDocs[h], insert: `${h}:`, doc: flyPatchSyntax.hookSlotDocs[h] }));
            return { start: pos - match[1].length, items: this.rank(items, match[1]) };
        }
        match = before.match(/@(\w*)$/);
        if (match) {
            let items = flyPatchSyntax.slots.map(s => ({ label: `@${s}`, detail: 'slot', insert: `@${s}`, doc: flyPatchSyntax.slotDocs[s] }));
            return { start: pos - match[0].length, items: this.rank(items, match[0]) };
        }
        match = before.match(/\$([\w.]*)$/);
        if (match) {
            let items = flyPatchSyntax.builtins.map(b => ({ label: `$${b}`, detail: 'built-in', insert: `$${b}`, doc: flyPatchSyntax.builtinDocs[b] }));
            return { start: pos - match[0].length, items: this.rank(items, match[0]) };
        }
        match = before.match(/(?:"([^"\n]+)"|([A-Za-z_]\w*))(?:\([^()\n]*\))?(?:\[[^\]\n]*\])?\??\.(\w*)$/);
        if (match) {
            let className = match[1] ? match[1] : this.resolveClass(match[2]);
            let info = className ? classes[className] : null;
            if (!info) {
                return null;
            }
            let items = [];
            for (let i = 0; i < info.o.length; i++) {
                let output = info.o[i];
                items.push({ label: output[0], detail: `output: ${output[1]}`, insert: output[0], doc: `Output ${i} (${output[1]}) of ${className}: a link you can connect to another node's input.` });
            }
            for (let input of info.i) {
                items.push({ label: input[0], detail: `input: ${input[1]}`, insert: input[0], doc: () => `Input of ${className}: reads its current value (or the link it holds).\n${this.inputDoc(input)}` });
            }
            return { start: pos - match[3].length, items: this.rank(items, match[3]) };
        }
        // After 'new': any installed node class (creating a node), and nothing else.
        match = before.match(/\bnew[ \t]+(?:"([^"\n]*)|([A-Za-z_]\w*)?)$/);
        if (match) {
            let typed = match[1] != null ? match[1] : (match[2] || '');
            let items = Object.keys(classes).map(name => ({ label: name, detail: classes[name].c || 'node', insert: `${this.classInsertText(name)} { `, doc: () => this.classDoc(name) }));
            return { start: pos - typed.length - (match[1] != null ? 1 : 0), items: this.rank(items, typed).slice(0, this.maxItems) };
        }
        let wordMatch = before.match(/[A-Za-z_]\w*$/);
        let word = wordMatch ? wordMatch[0] : '';
        let brace = this.findOpenBrace(before);
        if (brace && this.isFieldPosition(brace.inner, word)) {
            let info = brace.className ? classes[brace.className] : null;
            if (!info) {
                return null;
            }
            let used = new Set();
            for (let i = 0; i < brace.inner.length; i++) {
                if (brace.inner[i].type == 'field') {
                    used.add(brace.inner[i].text);
                }
            }
            let items = [];
            for (let input of info.i) {
                if (!used.has(input[0])) {
                    items.push({ label: input[0], detail: `${input[1]}${input[2] ? '' : ' (optional)'}`, insert: `${input[0]}: `, doc: () => this.inputDoc(input) });
                }
            }
            return { start: pos - word.length, items: this.rank(items, word) };
        }
        if (!manual && word.length < 2) {
            return null;
        }
        let items = [];
        let atLineStart = /^\s*[A-Za-z_]*$/.test(lineBefore);
        if (atLineStart) {
            for (let k of flyPatchSyntax.statementKeywords) {
                items.push({ label: k, detail: 'keyword', insert: `${k} `, doc: flyPatchSyntax.keywordDocs[k] });
            }
        }
        for (let k of flyPatchSyntax.wordKeywords.concat(flyPatchSyntax.constants)) {
            items.push({ label: k, detail: 'keyword', insert: k == 'new' ? 'new ' : k, doc: flyPatchSyntax.keywordDocs[k] });
        }
        for (let f of flyPatchSyntax.functions) {
            items.push({ label: f, detail: 'function', insert: `${f}(`, doc: flyPatchSyntax.functionDocs[f] });
        }
        for (let v of this.scriptVariables()) {
            items.push({ label: v, detail: 'variable', insert: v });
        }
        // A class name outside 'new' finds existing nodes, so only classes in the workflow make sense (all of them before the first preview).
        let inWorkflow = this.getWorkflowClasses();
        for (let name of Object.keys(inWorkflow || classes)) {
            let detail = inWorkflow ? `${inWorkflow[name]} in the workflow` : ((classes[name] && classes[name].c) || 'node');
            items.push({ label: name, detail: detail, insert: this.classInsertText(name), doc: () => this.classDoc(name) });
        }
        return { start: pos - word.length, items: this.rank(items, word).slice(0, this.maxItems) };
    }

    /** Returns true if a string token has no closing quote yet. */
    isUnterminated(tokenText) {
        if (tokenText.startsWith('"""') || tokenText.startsWith("'''")) {
            return tokenText.length < 6 || !tokenText.endsWith(tokenText.substring(0, 3));
        }
        let quote = tokenText[0];
        return tokenText.length < 2 || !tokenText.endsWith(quote) || tokenText.endsWith(`\\${quote}`);
    }

    /** True if the brace content ends at a spot where an input name is expected: right after '{' or ',', or on a new line after a value (optionally with a partial word typed). */
    isFieldPosition(inner, word) {
        let end = inner.length;
        if (word.length > 0 && end > 0 && inner[end - 1].text == word) {
            end--;
        }
        let sawNewline = false;
        for (let i = end - 1; i >= 0; i--) {
            let t = inner[i];
            if (t.type == 'space') {
                if (t.text.includes('\n')) {
                    sawNewline = true;
                }
                continue;
            }
            if (t.type == 'comment') {
                continue;
            }
            if (t.text == ',') {
                return true;
            }
            if (t.text == ':') {
                return false;
            }
            return sawNewline;
        }
        return true;
    }

    /** Suggestions inside a string: the dropdown values of the enclosing node input (also inside model("...")). */
    stringSuggestions(before, stringToken, pos) {
        let classes = this.getClasses() || {};
        let lineStart = before.lastIndexOf('\n') + 1;
        let stringStart = lineStart + stringToken.start;
        let quoteLength = stringToken.text.startsWith('"""') || stringToken.text.startsWith("'''") ? 3 : 1;
        let typed = stringToken.text.substring(quoteLength);
        let head = before.substring(0, stringStart);
        let fieldMatch = head.match(/([A-Za-z_]\w*|"[^"\n]+")\s*:\s*(?:model\s*\(\s*)?$/);
        let setMatch = head.match(/(?:"([^"\n]+)"|([A-Za-z_]\w*))(?:\([^()\n]*\))?(?:\[[^\]\n]*\])?\??\.([A-Za-z_]\w*)\s*=\s*(?:model\s*\(\s*)?$/);
        let className = null;
        let inputName = null;
        if (fieldMatch) {
            let brace = this.findOpenBrace(head.replace(/model\s*\(\s*$/, ''));
            className = brace ? brace.className : null;
            inputName = fieldMatch[1].replaceAll('"', '');
        }
        else if (setMatch) {
            className = setMatch[1] ? setMatch[1] : this.resolveClass(setMatch[2]);
            inputName = setMatch[3];
        }
        if (!className || !classes[className]) {
            return null;
        }
        let input = classes[className].i.find(i => i[0] == inputName);
        if (!input || !input[3]) {
            return null;
        }
        let isModel = /model\s*\(\s*$/.test(head);
        let quote = stringToken.text.substring(0, quoteLength);
        let items = [];
        for (let option of input[3]) {
            let display = isModel ? option.replaceAll('\\', '/') : option;
            items.push({ label: display, detail: isModel ? 'model' : inputName, insert: display.replaceAll('\\', '\\\\').replaceAll(quote[0], `\\${quote[0]}`), quote: quote });
        }
        return { start: stringStart + quoteLength, items: this.rank(items, typed) };
    }
}
