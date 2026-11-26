/**
 * Several values in one parameter: the FlyPatch group's scripts are kept in the FlyPatch Script, Script Name and Settings parameters, entry by
 * entry. Entries are joined by a line holding only ASCII's record separator (U+001E); a record separator or escape (U+001B) inside an entry gets
 * an escape in front. A single entry is written as it is, so one script looks exactly like a plain value. Same rules as Lang/ScriptList.cs.
 */
class FlyPatchList {
    /** The separator character between entries. */
    static separator = '\u001E';

    /** The escape character: the character after it is part of the entry. */
    static escape = '\u001B';

    /** Joins entries (strings) into one value. */
    static join(entries) {
        let escaped = [];
        for (let entry of entries) {
            escaped.push(`${entry || ''}`.replaceAll(FlyPatchList.escape, FlyPatchList.escape + FlyPatchList.escape).replaceAll(FlyPatchList.separator, FlyPatchList.escape + FlyPatchList.separator));
        }
        return escaped.join(`\n${FlyPatchList.separator}\n`);
    }

    /** Splits a value into its entries (one entry for a plain value). */
    static split(value) {
        let text = `${value || ''}`;
        let entries = [];
        let current = '';
        for (let i = 0; i < text.length; i++) {
            let c = text[i];
            if (c == FlyPatchList.escape && i + 1 < text.length) {
                i++;
                current += text[i];
            }
            else if (c == FlyPatchList.separator) {
                entries.push(current);
                current = '';
            }
            else {
                current += c;
            }
        }
        entries.push(current);
        // The separator's own line breaks belong to the joiner, not the entries.
        for (let i = 0; i < entries.length; i++) {
            if (i > 0 && entries[i].startsWith('\n')) {
                entries[i] = entries[i].substring(1);
            }
            if (i < entries.length - 1 && entries[i].endsWith('\n')) {
                entries[i] = entries[i].substring(0, entries[i].length - 1);
            }
        }
        return entries;
    }
}

/**
 * Controls for one script's 'param' lines, built with Swarm's own parameter inputs (slider, number, checkbox, dropdown or text, with the usual
 * '?' help). The script text keeps its defaults: the values set with the controls are settings ('name=value', see parseSettings), which the
 * FlyPatch group keeps in the FlyPatch Settings parameter, so they show in image metadata and presets can set them.
 */
class FlyPatchParamControls {
    /**
     * @param host Element to render the controls into.
     * @param idPrefix Prefix for the inputs' element IDs, unique per script in the list.
     * @param getText Returns the script's current text.
     * @param getSettings Returns the current settings ({name: text}, from parseSettings).
     * @param setValue Called with (param, value) after a control changed.
     * @param getChoices Returns the known choices of the script's params that list a node input's ({name: [choices]}).
     */
    constructor(host, idPrefix, getText, getSettings, setValue, getChoices) {
        this.host = host;
        this.idPrefix = idPrefix;
        this.getText = getText;
        this.getSettings = getSettings;
        this.setValue = setValue;
        this.getChoices = getChoices;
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

    /** Splits text into simple tokens: strings, numbers, names, brackets, commas, '=', '.', a trailing comment. Returns [{text, start, end}] or null. */
    static tokenize(text) {
        let regex = /\s*("(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*'|-?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?|-?\.\d+|[A-Za-z_]\w*|[\[\],=.]|#.*)/y;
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
     * Parses a 'param' line: {name, value, isFloat, min, max, choices, fromNode, description, valueStart, valueEnd}, or null. fromNode is true
     * for choices from a node's input ('in Node.input'): the server looks those up (see getChoices in the constructor).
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
            // Numbers only, as on the server (which reports anything else): the bounds go into Swarm's slider HTML as they are.
            if (min && max && typeof value.value == 'number' && typeof min.value == 'number' && typeof max.value == 'number') {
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
        else if (tokens[i] && tokens[i].text == 'in' && tokens[i + 2] && tokens[i + 2].text == '.') {
            param.fromNode = true;
            i += 4;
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

    /**
     * Parses settings text, eg 'amount=0.8, method=lanczos, label="a, b"', into {name: text} (later entries win; entries without 'name=' are
     * skipped). Entries are separated by commas or new lines; an unquoted value also ends where the next 'name=' starts, so settings that a
     * preset's '{value}' joined with a space still read apart. Mirrors FlyPatchPromptTags.ParseSettings on the server.
     */
    static parseSettings(text) {
        let settings = {};
        text = text || '';
        let keyRegex = /([A-Za-z_][A-Za-z0-9_]*)[ \t]*=/y;
        let endRegex = /[,\n]|\s(?=[A-Za-z_][A-Za-z0-9_]*[ \t]*=)/g;
        let findEnd = (from) => {
            endRegex.lastIndex = from;
            let match = endRegex.exec(text);
            return match ? match.index : text.length;
        };
        let i = 0;
        while (i < text.length) {
            if (text[i] == ',' || /\s/.test(text[i])) {
                i++;
                continue;
            }
            keyRegex.lastIndex = i;
            let key = keyRegex.exec(text);
            if (!key) {
                i = Math.max(findEnd(i), i + 1);
                continue;
            }
            i = keyRegex.lastIndex;
            let value = null;
            let start = i;
            while (text[start] == ' ' || text[start] == '\t') {
                start++;
            }
            if (text[start] == '"' || text[start] == "'") {
                let quote = text[start];
                let out = '';
                for (let j = start + 1; j < text.length; j++) {
                    if (text[j] == '\\' && j + 1 < text.length) {
                        j++;
                        out += text[j] == 'n' ? '\n' : (text[j] == 't' ? '\t' : text[j]);
                    }
                    else if (text[j] == quote) {
                        value = out;
                        i = j + 1;
                        break;
                    }
                    else {
                        out += text[j];
                    }
                }
            }
            if (value == null) {
                let end = findEnd(i);
                value = text.substring(i, end).trim();
                i = end;
            }
            settings[key[1]] = value;
        }
        return settings;
    }

    /** Writes settings ({name: text}) as settings text, quoting values that wouldn't read back as they are. */
    static formatSettings(settings) {
        let parts = [];
        for (let name of Object.keys(settings)) {
            let value = `${settings[name]}`;
            let needsQuotes = value.length == 0 || /[,\n"'\\]|^\s|\s$/.test(value) || /\s[A-Za-z_][A-Za-z0-9_]*[ \t]*=/.test(value);
            if (needsQuotes) {
                value = `"${value.replace(/\\/g, '\\\\').replace(/"/g, '\\"').replace(/\n/g, '\\n').replace(/\t/g, '\\t')}"`;
            }
            parts.push(`${name}=${value}`);
        }
        return parts.join(', ');
    }

    /** A setting's text as a param value of the param's kind, or the param's default if it doesn't fit (the server reports that). */
    static settingValue(param, text) {
        if (text == null) {
            return param.value;
        }
        if (param.choices) {
            let number = parseFloat(text);
            let choice = param.choices.find(c => typeof c == 'number' ? c == number : `${c}` == text);
            return choice === undefined ? param.value : choice;
        }
        if (typeof param.value == 'boolean') {
            let lower = text.toLowerCase();
            return lower == 'true' ? true : (lower == 'false' ? false : param.value);
        }
        if (typeof param.value == 'number') {
            let number = parseFloat(text);
            return isNaN(number) ? param.value : number;
        }
        return text;
    }

    /** A control's value as setting text. */
    static settingText(param, value) {
        return typeof value == 'string' ? value : FlyPatchParamControls.format(value, param.isFloat);
    }

    /** Builds the controls for the script's current text, showing the current settings' values. */
    render() {
        let lines = this.getText().split('\n');
        let settings = this.getSettings();
        let nodeChoices = this.getChoices();
        let html = '';
        let runnables = [];
        this.params = {};
        for (let i = 0; i < lines.length; i++) {
            let param = FlyPatchParamControls.parseParam(lines[i]);
            if (param) {
                this.params[i] = param;
                let value = FlyPatchParamControls.settingValue(param, settings[param.name]);
                let choices = param.fromNode ? nodeChoices[param.name] : null;
                if (choices) {
                    // The value can be missing from the list (eg part of a name, or a file newer than the list): it stays selected, at the top.
                    param.choices = choices.includes(value) ? choices : [value, ...choices];
                }
                let control = getHtmlForParam(this.swarmParam(param, value), '');
                html += `<div class="flypatch-pc-row" data-line="${i}" data-name="${escapeHtmlNoBr(param.name)}">${control.html}</div>`;
                if (control.runnable) {
                    runnables.push(control.runnable);
                }
            }
        }
        this.host.innerHTML = html;
        this.host.style.display = html.length > 0 ? '' : 'none';
        // Swarm's setup for its inputs (eg keeping a slider and its number box in step). Before listening to the inputs, since the slider setup
        // sends an input event from each number box, which isn't a change by the user (it would turn the FlyPatch group on at every redraw).
        for (let runnable of runnables) {
            runnable();
        }
        for (let row of this.host.querySelectorAll('.flypatch-pc-row')) {
            this.bindRow(row);
        }
    }

    /**
     * A script 'param' described the way Swarm describes its own parameters, so Swarm's own parameter builder (getHtmlForParam) makes its control
     * (slider, number, checkbox, dropdown or text box, with the '?' help), exactly as for Swarm's parameters. The ID is FlyPatch's own, so it
     * never matches one of Swarm's parameters.
     */
    swarmParam(param, value) {
        // Escaped, as Swarm's help keeps basic HTML (links included), and scripts can come from anyone (eg with an image's parameters).
        let swarmParam = { id: `${this.idPrefix}_${param.name}`, name: FlyPatchParamControls.labelFor(param), description: escapeHtmlNoBr(param.description || `Setting '${param.name}' of this script.`),
            feature_flag: null, toggleable: false, no_popover: false };
        if (param.choices) {
            // Swarm escapes the choices where it shows them as HTML.
            return { ...swarmParam, type: 'dropdown', values: param.choices.map(c => `${c}`), default: `${value}` };
        }
        if (typeof value == 'boolean') {
            return { ...swarmParam, type: 'boolean', default: value };
        }
        if (typeof value == 'number') {
            let type = param.isFloat ? 'decimal' : 'integer';
            if (param.min != null) {
                let step = param.isFloat ? FlyPatchParamControls.niceStep(param.min, param.max) : 1;
                return { ...swarmParam, type: type, view_type: 'slider', min: param.min, max: param.max, step: step, default: value };
            }
            return { ...swarmParam, type: type, view_type: 'small', min: -1e15, max: 1e15, step: param.isFloat ? 'any' : 1, default: value };
        }
        return { ...swarmParam, type: 'text', view_type: 'normal', default: value };
    }

    /** Wires a row's input: any change sets the param's value. */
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
            // The controls already show it, so they aren't rebuilt (that would interrupt dragging a slider).
            this.setValue(param, value);
        };
        input.addEventListener('change', commit);
        if (input.tagName == 'TEXTAREA' || input.type == 'number') {
            input.addEventListener('input', commit);
        }
    }
}
