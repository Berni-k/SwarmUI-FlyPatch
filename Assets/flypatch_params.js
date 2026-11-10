/**
 * Controls for one script's 'param' lines (a slider, dropdown, checkbox or box each). Changing a control rewrites that param's default in the
 * script text, so the values live in the script itself, and are saved with presets and image metadata like the rest of it.
 */
class FlyPatchParamControls {
    /**
     * @param host Element to render the controls into.
     * @param getText Returns the script's current text.
     * @param setText Called with the new text after a control changed it.
     */
    constructor(host, getText, setText) {
        this.host = host;
        this.getText = getText;
        this.setText = setText;
        this.render();
    }

    /** Splits text into simple tokens: strings, numbers, names, brackets, commas, '=', a trailing comment. Returns [{text, start, end}] or null. */
    static tokenize(text) {
        let regex = /\s*("(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*'|-?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?|-?\.\d+|[A-Za-z_]\w*|[\[\],=]|#.*)/y;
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
    static literal(token) {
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
    static format(value, isFloat) {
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
    static parseParam(line) {
        let tokens = FlyPatchParamControls.tokenize(line);
        if (!tokens || tokens.length < 4 || tokens[0].text != 'param' || tokens[0].start != 0 || !/^[A-Za-z_]\w*$/.test(tokens[1].text) || tokens[2].text != '=') {
            return null;
        }
        let value = FlyPatchParamControls.literal(tokens[3]);
        if (!value) {
            return null;
        }
        let param = { name: tokens[1].text, value: value.value, isFloat: !!value.isFloat, valueStart: tokens[3].start, valueEnd: tokens[3].end, description: '' };
        let i = 4;
        if (tokens[i] && tokens[i].text == 'between' && tokens[i + 2] && tokens[i + 2].text == 'and') {
            let min = FlyPatchParamControls.literal(tokens[i + 1]);
            let max = FlyPatchParamControls.literal(tokens[i + 3]);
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
                let choice = FlyPatchParamControls.literal(tokens[i]);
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

    /** All the params a script declares, in order. */
    static paramsOf(text) {
        return text.split('\n').map(l => FlyPatchParamControls.parseParam(l)).filter(p => p);
    }

    /** The script with every param's value replaced by a placeholder, to compare scripts while ignoring their settings. */
    static withoutParamValues(text) {
        return text.split('\n').map(line => {
            let param = FlyPatchParamControls.parseParam(line);
            return param ? line.substring(0, param.valueStart) + '?' + line.substring(param.valueEnd) : line;
        }).join('\n');
    }

    /** Builds the controls for the script's current text. */
    render() {
        let lines = this.getText().split('\n');
        let html = '';
        for (let i = 0; i < lines.length; i++) {
            let param = FlyPatchParamControls.parseParam(lines[i]);
            if (param) {
                html += this.controlHtml(param, i);
            }
        }
        this.host.innerHTML = html;
        this.host.style.display = html.length > 0 ? '' : 'none';
        for (let row of this.host.querySelectorAll('.flypatch-pc-row')) {
            this.bindRow(row);
        }
    }

    /** HTML for one param's control row. */
    controlHtml(param, lineIndex) {
        let value = param.value;
        let label = `<span class="flypatch-pc-label" title="${escapeHtmlNoBr(param.description || param.name)}">${escapeHtmlNoBr(param.name)}</span>`;
        let control;
        if (param.choices) {
            let options = param.choices.map(c => `<option value="${escapeHtmlNoBr(JSON.stringify(c))}"${c == value ? ' selected' : ''}>${escapeHtmlNoBr(`${c}`)}</option>`).join('');
            control = `<select class="flypatch-pc-input" data-kind="choice">${options}</select>`;
        }
        else if (typeof value == 'boolean') {
            control = `<input type="checkbox" class="flypatch-pc-input" data-kind="bool"${value ? ' checked' : ''}>`;
        }
        else if (typeof value == 'number' && param.min != null) {
            let step = param.isFloat ? Math.max((param.max - param.min) / 100, 0.000001) : 1;
            control = `<input type="range" class="flypatch-pc-slider" min="${param.min}" max="${param.max}" step="${step}" value="${value}"><input type="number" class="flypatch-pc-input flypatch-pc-number" data-kind="number" min="${param.min}" max="${param.max}" step="${param.isFloat ? 'any' : 1}" value="${value}">`;
        }
        else if (typeof value == 'number') {
            control = `<input type="number" class="flypatch-pc-input flypatch-pc-number" data-kind="number" step="${param.isFloat ? 'any' : 1}" value="${value}">`;
        }
        else {
            control = `<input type="text" class="flypatch-pc-input flypatch-pc-text" data-kind="text" value="${escapeHtmlNoBr(`${value}`)}">`;
        }
        let description = param.description ? `<span class="flypatch-pc-desc">${escapeHtmlNoBr(param.description)}</span>` : '';
        return `<div class="flypatch-pc-row" data-line="${lineIndex}" data-name="${escapeHtmlNoBr(param.name)}" data-float="${param.isFloat ? 1 : 0}">${label}${control}${description}</div>`;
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

    /** Writes a control's value into its 'param' line. The controls already show it, so they aren't rebuilt (that would interrupt dragging a slider). */
    write(row, value) {
        let lines = this.getText().split('\n');
        let index = parseInt(row.dataset.line);
        let param = lines[index] == null ? null : FlyPatchParamControls.parseParam(lines[index]);
        if (!param || param.name != row.dataset.name) {
            return;
        }
        lines[index] = lines[index].substring(0, param.valueStart) + FlyPatchParamControls.format(value, row.dataset.float == '1') + lines[index].substring(param.valueEnd);
        this.setText(lines.join('\n'));
    }
}
