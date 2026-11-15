/**
 * Controls for one script's 'param' lines, built with Swarm's own parameter inputs (slider, number, checkbox, dropdown or text, with the usual
 * '?' help). Changing a control rewrites that param's default in the script text, so the values live in the script itself, and are saved with
 * presets and image metadata like the rest of it.
 */
class FlyPatchParamControls {
    /**
     * @param host Element to render the controls into.
     * @param idPrefix Prefix for the inputs' element IDs, unique per script in the list.
     * @param getText Returns the script's current text.
     * @param setText Called with the new text after a control changed it.
     */
    constructor(host, idPrefix, getText, setText) {
        this.host = host;
        this.idPrefix = idPrefix;
        this.getText = getText;
        this.setText = setText;
        /** The parsed params, by line index. */
        this.params = {};
        this.render();
    }

    /** A round slider step for a range: about a hundredth of it, as 1, 2 or 5 times a power of ten. */
    static niceStep(min, max) {
        let raw = Math.max((max - min) / 100, 0.000001);
        let power = Math.pow(10, Math.floor(Math.log10(raw)));
        let scaled = raw / power;
        return Number(((scaled <= 1 ? 1 : (scaled <= 2 ? 2 : (scaled <= 5 ? 5 : 10))) * power).toPrecision(6));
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
        if (tokens[i] && tokens[i].text == 'as' && tokens[i + 1]) {
            let label = FlyPatchParamControls.literal(tokens[i + 1]);
            if (label && typeof label.value == 'string' && label.value.trim().length > 0) {
                param.label = label.value;
            }
            i += 2;
        }
        if (tokens[i] && tokens[i].text.startsWith('#')) {
            param.description = tokens[i].text.substring(1).trim();
        }
        return param;
    }

    /** The label a param's control shows: its 'as "Label"', or else its name made readable (eg upscale_factor or upscaleFactor becomes "Upscale factor"). */
    static labelFor(param) {
        if (param.label) {
            return param.label;
        }
        let words = param.name.replace(/([a-z0-9])([A-Z])/g, '$1 $2').split(/[_\s]+/).filter(w => w.length > 0);
        // All-caps words (eg VAE, CFG) keep their case; the rest are lowercased.
        let text = words.map(w => w.length > 1 && w == w.toUpperCase() && /[A-Z]/.test(w) ? w : w.toLowerCase()).join(' ');
        return text.length > 0 ? text[0].toUpperCase() + text.substring(1) : param.name;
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
        this.params = {};
        for (let i = 0; i < lines.length; i++) {
            let param = FlyPatchParamControls.parseParam(lines[i]);
            if (param) {
                this.params[i] = param;
                html += this.controlHtml(param, i);
            }
        }
        this.host.innerHTML = html;
        this.host.style.display = html.length > 0 ? '' : 'none';
        for (let row of this.host.querySelectorAll('.flypatch-pc-row')) {
            this.bindRow(row);
        }
        // Swarm's slider setup: keeps the slider and its number box in step.
        enableSlidersIn(this.host);
    }

    /** HTML for one param's control: Swarm's input for its kind of value, with the description as its '?' help. */
    controlHtml(param, lineIndex) {
        let id = `${this.idPrefix}_${param.name}`;
        let value = param.value;
        let label = FlyPatchParamControls.labelFor(param);
        let description = param.description || `Setting '${param.name}' of this script.`;
        let html;
        let type;
        if (param.choices) {
            type = 'dropdown';
            html = makeDropdownInput(null, id, '', label, description, param.choices.map(c => `${c}`), `${value}`, false, true, null, false);
        }
        else if (typeof value == 'boolean') {
            type = 'boolean';
            html = makeCheckboxInput(null, id, '', label, description, value, false, false, true);
        }
        else if (typeof value == 'number' && param.min != null) {
            type = param.isFloat ? 'decimal' : 'integer';
            let step = param.isFloat ? FlyPatchParamControls.niceStep(param.min, param.max) : 1;
            html = makeSliderInput(null, id, '', label, description, value, param.min, param.max, param.min, param.max, step, false, false, true);
        }
        else if (typeof value == 'number') {
            type = param.isFloat ? 'decimal' : 'integer';
            html = makeNumberInput(null, id, '', label, description, value, -1e15, 1e15, param.isFloat ? 'any' : 1, 'small', false, true);
        }
        else {
            type = 'text';
            html = makeTextInput(null, id, '', label, description, value, 'normal', '', false, false, true);
        }
        return `<div class="flypatch-pc-row" data-line="${lineIndex}" data-name="${escapeHtmlNoBr(param.name)}">${makeGenericPopover(id, label, type, description, '')}${html}</div>`;
    }

    /** Wires a row's input: any change rewrites the script. */
    bindRow(row) {
        let param = this.params[row.dataset.line];
        let input = row.querySelector('.auto-slider-number, .auto-number, .auto-checkbox, .auto-dropdown, .auto-text');
        if (!param || !input) {
            return;
        }
        let read = () => {
            if (param.choices) {
                return param.choices[input.selectedIndex];
            }
            if (typeof param.value == 'boolean') {
                return input.checked;
            }
            if (typeof param.value == 'number') {
                return parseFloat(input.value);
            }
            return input.value;
        };
        let commit = () => {
            let value = read();
            if (value == null || (typeof value == 'number' && isNaN(value))) {
                return;
            }
            this.write(row, value);
        };
        input.addEventListener('change', commit);
        if (input.tagName == 'TEXTAREA' || input.type == 'number') {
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
        let line = lines[index].substring(0, param.valueStart) + FlyPatchParamControls.format(value, param.isFloat) + lines[index].substring(param.valueEnd);
        if (line == lines[index]) {
            return;
        }
        lines[index] = line;
        this.setText(lines.join('\n'));
    }
}
