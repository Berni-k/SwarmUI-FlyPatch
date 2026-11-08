/** Static FlyPatch language data and a tokenizer used for syntax highlighting and autocomplete. */
class FlyPatchSyntax {
    constructor() {
        /** Keywords that only count at the start of a statement. */
        this.statementKeywords = ['on', 'set', 'unset', 'reroute', 'splice', 'remove', 'bypass', 'save', 'if', 'elif', 'else', 'for', 'require', 'log', 'dump', 'fail'];
        /** Keywords that count anywhere. */
        this.wordKeywords = ['and', 'or', 'not', 'in', 'after', 'before', 'via', 'as', 'first', 'last', 'new', 'has', 'from', 'to'];
        /** Literal constants. */
        this.constants = ['true', 'false', 'null'];
        /** Hook names, as written after 'on'. */
        this.hooks = ['model', 'every_model', 'pre_sample', 'post_sample', 'pre_decode', 'image', 'final_image', 'final', 'raw'];
        /** Hook descriptions, for autocomplete. */
        this.hookDocs = {
            model: 'After the base model loads, before prompts',
            every_model: 'Inside every model load ($load.type)',
            pre_sample: 'Right before the main sampler',
            post_sample: 'Right after the main sampler',
            pre_decode: 'Before the main VAE decode',
            image: 'Right after the main decode',
            final_image: 'Right before the final save',
            final: 'Graph-only, before Swarm cleanup',
            raw: 'Graph-only, after everything'
        };
        /** Slot names, without '@'. */
        this.slots = ['model', 'clip', 'vae', 'positive', 'negative', 'latent', 'image', 'media', 'init_image', 'mask'];
        /** Built-in variable names, without '$'. */
        this.builtins = ['seed', 'steps', 'cfg', 'width', 'height', 'prompt', 'negative', 'features', 'model.name', 'model.class', 'model.compat', 'load.type', 'param.', 'in', 'prev'];
        /** Built-in function names. */
        this.functions = ['min', 'max', 'round', 'floor', 'ceil', 'abs', 'int', 'float', 'str', 'lower', 'upper', 'exists', 'count', 'model', 'has_model', 'has_node', 'id'];
        /** Token matcher. Groups: 1 comment, 2 string, 3 builtin, 4 slot, 5 number, 6 identifier, 7 operator, 8 whitespace, 9 anything else. */
        this.tokenRegex = /(#[^\n]*)|("""[\s\S]*?(?:"""|$)|'''[\s\S]*?(?:'''|$)|"(?:[^"\\\n]|\\.)*"?|'(?:[^'\\\n]|\\.)*'?)|(\$[A-Za-z_]\w*)|(@[A-Za-z_]\w*)|(0x[0-9a-fA-F]+|\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)|([A-Za-z_]\w*)|(->|==|!=|<=|>=|~=|\/\/|[{}()\[\],:.=<>+\-*\/%~?|])|(\s+)|([\s\S])/g;
    }

    /** Returns the next non-whitespace character at or after the given index (comments are not skipped). */
    nextChar(text, index) {
        while (index < text.length) {
            let c = text[index];
            if (c != ' ' && c != '\t' && c != '\n' && c != '\r') {
                return c;
            }
            index++;
        }
        return '';
    }

    /** Splits source text into tokens of the form {type, text, start}. */
    tokenize(text) {
        let tokens = [];
        let brackets = [];
        let lineStart = true;
        let prev = null;
        let prevPrev = null;
        this.tokenRegex.lastIndex = 0;
        let match;
        while ((match = this.tokenRegex.exec(text)) != null) {
            let value = match[0];
            let start = match.index;
            let end = start + value.length;
            let type = 'plain';
            if (match[1] != null) {
                type = 'comment';
            }
            else if (match[2] != null) {
                type = this.nextChar(text, end) == '{' ? 'class' : 'string';
            }
            else if (match[3] != null) {
                type = 'builtin';
            }
            else if (match[4] != null) {
                type = 'slot';
            }
            else if (match[5] != null) {
                type = prev && prev.text == '.' ? 'member' : 'number';
            }
            else if (match[6] != null) {
                type = this.identType(text, value, end, brackets, lineStart, prev, prevPrev);
            }
            else if (match[7] != null) {
                type = 'op';
                if (value == '{' || value == '(' || value == '[') {
                    brackets.push(value);
                    type = 'punct';
                }
                else if (value == '}' || value == ')' || value == ']') {
                    brackets.pop();
                    type = 'punct';
                }
                else if (value == ',' || value == ':' || value == '.') {
                    type = 'punct';
                }
            }
            else if (match[8] != null) {
                type = 'space';
                if (brackets.length == 0 && value.includes('\n')) {
                    lineStart = true;
                }
            }
            tokens.push({ type: type, text: value, start: start });
            if (type != 'space' && type != 'comment') {
                prevPrev = prev;
                prev = tokens[tokens.length - 1];
                lineStart = false;
            }
            if (value.length == 0) {
                this.tokenRegex.lastIndex++;
            }
        }
        return tokens;
    }

    /** Decides the highlight type of an identifier from its surroundings. */
    identType(text, value, end, brackets, lineStart, prev, prevPrev) {
        let next = this.nextChar(text, end);
        if (prev && prev.text == 'on' && prev.type == 'keyword' && this.hooks.includes(value)) {
            return 'hook';
        }
        if (prev && prev.text == '.') {
            return 'member';
        }
        if (lineStart && this.statementKeywords.includes(value) && next != '=') {
            return 'keyword';
        }
        if (this.constants.includes(value)) {
            return 'constant';
        }
        if (this.wordKeywords.includes(value)) {
            return 'keyword';
        }
        if (next == '{') {
            return 'class';
        }
        let top = brackets.length > 0 ? brackets[brackets.length - 1] : null;
        if (next == ':' && (top == '{' || top == '(')) {
            return 'field';
        }
        if (next == '(' && this.functions.includes(value)) {
            return 'function';
        }
        if (/^[A-Z]/.test(value)) {
            return 'class';
        }
        return 'ident';
    }

    /** Returns highlighted HTML for the given text. */
    toHtml(text) {
        let html = '';
        for (let token of this.tokenize(text)) {
            if (token.type == 'space' || token.type == 'plain') {
                html += escapeHtmlNoBr(token.text);
            }
            else {
                html += `<span class="fp-${token.type}">${escapeHtmlNoBr(token.text)}</span>`;
            }
        }
        return html;
    }
}

flyPatchSyntax = new FlyPatchSyntax();

/** Puts a syntax-highlighted layer behind a textarea (the textarea's own text is made transparent, its caret and selection stay usable). */
class FlyPatchHighlightBox {
    /**
     * @param textarea The textarea to enhance.
     * @param onUpdate Optional callback after every re-highlight.
     */
    constructor(textarea, onUpdate = null) {
        /** The enhanced textarea. */
        this.textarea = textarea;
        /** Optional callback after every re-highlight. */
        this.onUpdate = onUpdate;
        /** Wrapper element around the layer and the textarea. */
        this.wrap = createDiv(null, 'flypatch-hl-wrap');
        textarea.parentElement.insertBefore(this.wrap, textarea);
        /** The highlight layer. */
        this.layer = document.createElement('pre');
        this.layer.className = 'flypatch-hl-layer';
        this.layer.setAttribute('aria-hidden', 'true');
        this.code = document.createElement('code');
        this.layer.appendChild(this.code);
        this.wrap.appendChild(this.layer);
        this.wrap.appendChild(textarea);
        textarea.classList.add('flypatch-hl-input');
        textarea.spellcheck = false;
        textarea.addEventListener('input', () => this.update());
        textarea.addEventListener('scroll', () => this.syncScroll());
        this.hookValueSetter();
        if (typeof ResizeObserver != 'undefined') {
            this.resizeObserver = new ResizeObserver(() => this.syncStyle());
            this.resizeObserver.observe(textarea);
        }
        this.syncStyle();
        this.update();
    }

    /** Makes programmatic 'textarea.value = x' assignments re-highlight too (Swarm sets param values that way). */
    hookValueSetter() {
        let descriptor = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value');
        let box = this;
        Object.defineProperty(this.textarea, 'value', {
            configurable: true,
            get() {
                return descriptor.get.call(this);
            },
            set(v) {
                descriptor.set.call(this, v);
                box.update();
            }
        });
    }

    /** Copies the textarea's text metrics and position onto the layer. */
    syncStyle() {
        let style = window.getComputedStyle(this.textarea);
        let props = ['fontFamily', 'fontSize', 'fontWeight', 'fontStyle', 'lineHeight', 'letterSpacing', 'wordSpacing', 'tabSize', 'textIndent', 'textTransform',
            'paddingTop', 'paddingRight', 'paddingBottom', 'paddingLeft', 'borderTopWidth', 'borderRightWidth', 'borderBottomWidth', 'borderLeftWidth',
            'borderTopStyle', 'borderRightStyle', 'borderBottomStyle', 'borderLeftStyle', 'borderRadius', 'boxSizing', 'whiteSpace', 'overflowWrap', 'wordBreak'];
        for (let prop of props) {
            this.layer.style[prop] = style[prop];
        }
        this.layer.style.borderColor = 'transparent';
        if (this.textarea.getAttribute('wrap') == 'off') {
            this.layer.style.whiteSpace = 'pre';
        }
        else {
            this.layer.style.whiteSpace = 'pre-wrap';
            this.layer.style.overflowWrap = 'break-word';
        }
        let bg = style.backgroundColor;
        if (bg && bg != 'rgba(0, 0, 0, 0)' && bg != 'transparent') {
            this.layer.style.backgroundColor = bg;
            this.textarea.style.backgroundColor = 'transparent';
        }
        /** The textarea's own right padding, before scrollbar compensation. */
        this.basePaddingRight = parseFloat(style.paddingRight) || 0;
        this.layer.style.top = `${this.textarea.offsetTop}px`;
        this.layer.style.left = `${this.textarea.offsetLeft}px`;
        this.layer.style.width = `${this.textarea.offsetWidth}px`;
        this.layer.style.height = `${this.textarea.offsetHeight}px`;
        this.syncScroll();
    }

    /** Widens the layer's right padding by the textarea's scrollbar width, so both wrap text at the same width. */
    syncScrollbar() {
        let style = window.getComputedStyle(this.textarea);
        let borders = (parseFloat(style.borderLeftWidth) || 0) + (parseFloat(style.borderRightWidth) || 0);
        let scrollbar = Math.max(0, this.textarea.offsetWidth - this.textarea.clientWidth - borders);
        let padding = `${(this.basePaddingRight || 0) + scrollbar}px`;
        if (this.layer.style.paddingRight != padding) {
            this.layer.style.paddingRight = padding;
        }
    }

    /** Re-highlights the current text. */
    update() {
        this.code.innerHTML = flyPatchSyntax.toHtml(this.textarea.value) + '\n ';
        this.syncScroll();
        if (this.onUpdate) {
            this.onUpdate();
        }
    }

    /** Matches the layer's scroll position (and scrollbar gap) to the textarea's. */
    syncScroll() {
        this.syncScrollbar();
        this.layer.scrollTop = this.textarea.scrollTop;
        this.layer.scrollLeft = this.textarea.scrollLeft;
    }
}

/** Code-editor keyboard behaviour for a textarea: tab indentation, auto-indent on enter. */
class FlyPatchCodeKeys {
    /**
     * @param textarea The textarea.
     * @param isBusy Function returning true while another handler (autocomplete) wants the keys.
     */
    constructor(textarea, isBusy) {
        /** The textarea. */
        this.textarea = textarea;
        /** Returns true while another handler owns the keys. */
        this.isBusy = isBusy;
        /** Indentation unit. */
        this.indent = '    ';
        textarea.addEventListener('keydown', e => this.onKeyDown(e));
    }

    /** Replaces the selection with text, keeping undo history where the browser supports it. */
    insertText(text) {
        this.textarea.focus();
        if (!document.execCommand('insertText', false, text)) {
            this.textarea.setRangeText(text, this.textarea.selectionStart, this.textarea.selectionEnd, 'end');
            this.textarea.dispatchEvent(new Event('input'));
        }
    }

    /** Handles tab, shift+tab and enter. */
    onKeyDown(e) {
        if (e.defaultPrevented || (this.isBusy && this.isBusy())) {
            return;
        }
        let ta = this.textarea;
        let value = ta.value;
        if (e.key == 'Tab' && !e.ctrlKey && !e.altKey) {
            e.preventDefault();
            let start = ta.selectionStart;
            let end = ta.selectionEnd;
            let lineStart = value.lastIndexOf('\n', start - 1) + 1;
            if (start == end && !e.shiftKey) {
                this.insertText(this.indent);
                return;
            }
            let blockEnd = end > start && value[end - 1] == '\n' ? end - 1 : end;
            let lines = value.substring(lineStart, blockEnd).split('\n');
            let changed = [];
            for (let line of lines) {
                if (e.shiftKey) {
                    changed.push(line.startsWith(this.indent) ? line.substring(this.indent.length) : line.replace(/^\t| {1,3}/, ''));
                }
                else {
                    changed.push(this.indent + line);
                }
            }
            let joined = changed.join('\n');
            ta.setSelectionRange(lineStart, blockEnd);
            this.insertText(joined);
            ta.setSelectionRange(lineStart, lineStart + joined.length);
            return;
        }
        if (e.key == 'Enter' && !e.ctrlKey && !e.shiftKey && !e.altKey) {
            let start = ta.selectionStart;
            let lineStart = value.lastIndexOf('\n', start - 1) + 1;
            let line = value.substring(lineStart, start);
            let indent = line.match(/^[ \t]*/)[0];
            let trimmed = line.replace(/#.*$/, '').trimEnd();
            if (trimmed.endsWith(':') || trimmed.endsWith('{')) {
                indent += this.indent;
            }
            e.preventDefault();
            this.insertText('\n' + indent);
        }
    }
}
