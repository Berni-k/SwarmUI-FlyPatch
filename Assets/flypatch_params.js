/**
 * Controls for script settings under the FlyPatch Script field: one per top-level 'param' line, and one group per 'use "name"' line (for the saved
 * script's params). Changing a control rewrites the script text (the param's default, or the value inside the 'use' braces), so the values live in
 * the script itself, and are saved with presets and image metadata like the rest of it.
 */
class FlyPatchParamControls {
    /**
     * @param textarea The FlyPatch Script parameter textarea.
     * @param host Element to render the controls into.
     */
    constructor(textarea, host) {
        this.textarea = textarea;
        this.host = host;
        /** Parsed param definitions of saved scripts, by name (null while loading, false if missing). */
        this.savedParams = {};
        /** Text the controls were last rendered for. */
        this.renderedText = null;
        this.textarea.addEventListener('input', () => this.scheduleRender());
        this.textarea.addEventListener('change', () => this.scheduleRender());
        this.render();
    }

    /** Re-renders shortly after the text changes (not for changes the controls made themselves). */
    scheduleRender() {
        clearTimeout(this.renderTimer);
        this.renderTimer = setTimeout(() => this.render(), 250);
    }

    /** Splits text into simple tokens: strings, numbers, names, brackets, commas, colons, '=', a trailing comment. Returns [{text, start, end}] or null. */
    tokenize(text) {
        let regex = /\s*("(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*'|-?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?|-?\.\d+|[A-Za-z_]\w*|[\[\]{},:=]|#.*)/y;
        let tokens = [];
        regex.lastIndex = 0;
        while (regex.lastIndex < text.length) {
            if (/^\s*$/.test(text.substring(regex.lastIndex))) {
                break;
            }
            let start = regex.lastIndex;
            let match = regex.exec(text);
            if (!match) {
                return null;
            }
            let tokenStart = start + match[0].indexOf(match[1]);
            tokens.push({ text: match[1], start: tokenStart, end: tokenStart + match[1].length });
        }
        return tokens;
    }

    /** Reads a literal token: {value, isFloat}, or null if it isn't a number, string or boolean. */
    literal(token) {
        if (!token) {
            return null;
        }
        let text = token.text;
        if (text == 'true' || text == 'false') {
            return { value: text == 'true' };
        }
        if (/^-?(\d|\.\d)/.test(text)) {
            return { value: parseFloat(text), isFloat: /[.eE]/.test(text) };
        }
        if (text.startsWith('"') || text.startsWith("'")) {
            let inner = text.substring(1, text.length - 1).replace(/\\(.)/g, (m, c) => c == 'n' ? '\n' : (c == 't' ? '\t' : c));
            return { value: inner };
        }
        return null;
    }

    /** Writes a value as a script literal (floats keep a decimal point, so the param stays a float). */
    format(value, isFloat) {
        if (typeof value == 'boolean') {
            return value ? 'true' : 'false';
        }
        if (typeof value == 'number') {
            let text = `${Number(value.toFixed(6))}`;
            return isFloat && !/[.eE]/.test(text) ? `${text}.0` : text;
        }
        return `"${`${value}`.replace(/\\/g, '\\\\').replace(/"/g, '\\"').replace(/\n/g, '\\n').replace(/\t/g, '\\t')}"`;
    }

    /**
     * Parses a 'param' line: {name, value, isFloat, min, max, choices, description, valueStart, valueEnd}, or null.
     * Only single-line, top-level params with literal values are understood (which is all the language allows).
     */
    parseParam(line) {
        let tokens = this.tokenize(line);
        if (!tokens || tokens.length < 4 || tokens[0].text != 'param' || tokens[0].start != 0 || !/^[A-Za-z_]\w*$/.test(tokens[1].text) || tokens[2].text != '=') {
            return null;
        }
        let value = this.literal(tokens[3]);
        if (!value) {
            return null;
        }
        let param = { name: tokens[1].text, value: value.value, isFloat: !!value.isFloat, valueStart: tokens[3].start, valueEnd: tokens[3].end, description: '' };
        let i = 4;
        if (tokens[i] && tokens[i].text == 'between' && tokens[i + 2] && tokens[i + 2].text == 'and') {
            let min = this.literal(tokens[i + 1]);
            let max = this.literal(tokens[i + 3]);
            if (min && max) {
                param.min = min.value;
                param.max = max.value;
                param.isFloat = param.isFloat || !!min.isFloat || !!max.isFloat;
            }
            i += 4;
        }
        else if (tokens[i] && tokens[i].text == 'in' && tokens[i + 1] && tokens[i + 1].text == '[') {
            param.choices = [];
            for (i += 2; tokens[i] && tokens[i].text != ']'; i++) {
                let choice = this.literal(tokens[i]);
                if (choice) {
                    param.choices.push(choice.value);
                }
            }
            i++;
        }
        if (tokens[i] && tokens[i].text.startsWith('#')) {
            param.description = tokens[i].text.substring(1).trim();
        }
        return param;
    }

    /** Parses a single-line 'use "name" { a: 1, ... }' line: {name, values: {param: value}, comment}, or null. */
    parseUse(line) {
        let tokens = this.tokenize(line);
        if (!tokens || tokens.length < 2 || tokens[0].text != 'use' || tokens[0].start != 0) {
            return null;
        }
        let name = this.literal(tokens[1]);
        if (!name || typeof name.value != 'string') {
            return null;
        }
        let use = { name: name.value, values: {}, comment: '' };
        let i = 2;
        if (tokens[i] && tokens[i].text == '{') {
            for (i++; tokens[i] && tokens[i].text != '}'; i++) {
                if (tokens[i + 1] && tokens[i + 1].text == ':') {
                    let key = this.literal(tokens[i]);
                    let fieldName = key && typeof key.value == 'string' ? key.value : tokens[i].text;
                    let value = this.literal(tokens[i + 2]);
                    if (value) {
                        use.values[fieldName] = value.value;
                    }
                    i += 2;
                }
            }
            if (!tokens[i]) {
                return null;
            }
            i++;
        }
        if (tokens[i] && tokens[i].text.startsWith('#')) {
            use.comment = tokens[i].text;
        }
        return use;
    }

    /** The params a saved script declares, loading it first if needed (re-renders when it arrives). Returns a list, null while loading, or false if missing. */
    paramsOfSaved(name) {
        if (name in this.savedParams) {
            return this.savedParams[name];
        }
        this.savedParams[name] = null;
        genericRequest('FlyPatchLoadScript', { name: name }, data => {
            this.savedParams[name] = data.script.split('\n').map(l => this.parseParam(l)).filter(p => p);
            this.renderedText = null;
            this.render();
        }, 0, () => {
            this.savedParams[name] = false;
            this.renderedText = null;
            this.render();
        });
        return null;
    }

    /** Forgets loaded saved scripts (eg after one was saved), so their params are read again. */
    forgetSaved() {
        this.savedParams = {};
        this.renderedText = null;
        this.render();
    }

    /** Builds the controls for the current text. */
    render() {
        let text = this.textarea.value;
        if (text == this.renderedText) {
            return;
        }
        this.renderedText = text;
        let lines = text.split('\n');
        let html = '';
        for (let i = 0; i < lines.length; i++) {
            let param = this.parseParam(lines[i]);
            if (param) {
                html += this.controlHtml(param, param.value, `data-line="${i}"`);
                continue;
            }
            let use = this.parseUse(lines[i]);
            if (!use) {
                continue;
            }
            let params = this.paramsOfSaved(use.name);
            html += `<div class="flypatch-pc-use" title="Settings of the saved script &quot;${escapeHtmlNoBr(use.name)}&quot;">${escapeHtmlNoBr(use.name)}</div>`;
            if (params == null) {
                html += `<div class="flypatch-pc-note">loading...</div>`;
            }
            else if (params === false) {
                // Strict: an empty list (a script without params) must not count as missing.
                html += `<div class="flypatch-pc-note fp-error">no saved script with that name</div>`;
            }
            else {
                for (let p of params) {
                    let value = p.name in use.values ? use.values[p.name] : p.value;
                    html += this.controlHtml(p, value, `data-line="${i}" data-use="${escapeHtmlNoBr(use.name)}"`);
                }
            }
        }
        this.host.innerHTML = html;
        this.host.style.display = html.length > 0 ? '' : 'none';
        for (let row of this.host.querySelectorAll('.flypatch-pc-row')) {
            this.bindRow(row);
        }
    }

    /** HTML for one param's control row. */
    controlHtml(param, value, attrs) {
        let label = `<span class="flypatch-pc-label" title="${escapeHtmlNoBr(param.description || param.name)}">${escapeHtmlNoBr(param.name)}</span>`;
        let control;
        let data = `data-name="${escapeHtmlNoBr(param.name)}" data-float="${param.isFloat ? 1 : 0}"`;
        if (param.choices) {
            let options = param.choices.map(c => `<option value="${escapeHtmlNoBr(JSON.stringify(c))}"${c == value ? ' selected' : ''}>${escapeHtmlNoBr(`${c}`)}</option>`).join('');
            control = `<select class="flypatch-pc-input" data-kind="choice">${options}</select>`;
        }
        else if (typeof param.value == 'boolean') {
            control = `<input type="checkbox" class="flypatch-pc-input" data-kind="bool"${value ? ' checked' : ''}>`;
        }
        else if (typeof param.value == 'number' && param.min != null) {
            let step = param.isFloat ? Math.max((param.max - param.min) / 100, 0.000001) : 1;
            control = `<input type="range" class="flypatch-pc-slider" min="${param.min}" max="${param.max}" step="${step}" value="${value}"><input type="number" class="flypatch-pc-input flypatch-pc-number" data-kind="number" min="${param.min}" max="${param.max}" step="${param.isFloat ? 'any' : 1}" value="${value}">`;
        }
        else if (typeof param.value == 'number') {
            control = `<input type="number" class="flypatch-pc-input flypatch-pc-number" data-kind="number" step="${param.isFloat ? 'any' : 1}" value="${value}">`;
        }
        else {
            control = `<input type="text" class="flypatch-pc-input flypatch-pc-text" data-kind="text" value="${escapeHtmlNoBr(`${value}`)}">`;
        }
        let description = param.description ? `<span class="flypatch-pc-desc">${escapeHtmlNoBr(param.description)}</span>` : '';
        return `<div class="flypatch-pc-row" ${attrs} ${data}>${label}${control}${description}</div>`;
    }

    /** Wires a row's inputs: the slider and number box follow each other, and any change rewrites the script. */
    bindRow(row) {
        let input = row.querySelector('.flypatch-pc-input');
        let slider = row.querySelector('.flypatch-pc-slider');
        let read = () => {
            switch (input.dataset.kind) {
                case 'choice':
                    return JSON.parse(input.value);
                case 'bool':
                    return input.checked;
                case 'number':
                    return parseFloat(input.value);
                default:
                    return input.value;
            }
        };
        let commit = () => {
            let value = read();
            if (typeof value == 'number' && isNaN(value)) {
                return;
            }
            this.write(row, value);
        };
        if (slider) {
            slider.addEventListener('input', () => {
                input.value = slider.value;
                commit();
            });
            input.addEventListener('input', () => {
                slider.value = input.value;
            });
        }
        input.addEventListener('change', commit);
        if (input.dataset.kind == 'text') {
            input.addEventListener('input', commit);
        }
    }

    /** Writes a control's value into the script line it belongs to. */
    write(row, value) {
        let lines = this.textarea.value.split('\n');
        let index = parseInt(row.dataset.line);
        let line = lines[index];
        let isFloat = row.dataset.float == '1';
        if (line == null) {
            return;
        }
        if (row.dataset.use == null) {
            let param = this.parseParam(line);
            if (!param || param.name != row.dataset.name) {
                return;
            }
            lines[index] = line.substring(0, param.valueStart) + this.format(value, isFloat) + line.substring(param.valueEnd);
        }
        else {
            let use = this.parseUse(line);
            let params = this.savedParams[row.dataset.use];
            if (!use || !params) {
                return;
            }
            let param = params.find(p => p.name == row.dataset.name);
            if (param && value == param.value) {
                delete use.values[row.dataset.name];
            }
            else {
                use.values[row.dataset.name] = value;
            }
            let fields = Object.keys(use.values).map(k => `${/^[A-Za-z_]\w*$/.test(k) ? k : this.format(k)}: ${this.format(use.values[k], (params.find(p => p.name == k) || {}).isFloat)}`);
            lines[index] = `use ${this.format(use.name)}${fields.length > 0 ? ` { ${fields.join(', ')} }` : ''}${use.comment ? `  ${use.comment}` : ''}`;
        }
        let text = lines.join('\n');
        if (text == this.textarea.value) {
            return;
        }
        // The controls already show this value: don't rebuild them (that would interrupt dragging a slider).
        this.renderedText = text;
        this.textarea.value = text;
        triggerChangeFor(this.textarea);
    }
}
