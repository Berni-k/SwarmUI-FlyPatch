/** Static FlyPatch language data and a tokenizer used for syntax highlighting and autocomplete. */
class FlyPatchSyntax {
    constructor() {
        /** Keywords that only count at the start of a statement. */
        this.statementKeywords = ['on', 'set', 'reroute', 'splice', 'remove', 'bypass', 'save', 'if', 'elif', 'else', 'for', 'require', 'log', 'fail', 'param'];
        /** Keywords that count anywhere. */
        this.wordKeywords = ['and', 'or', 'not', 'in', 'after', 'before', 'as', 'first', 'last', 'new', 'has', 'from', 'to', 'between', 'branch'];
        /** Literal constants. */
        this.constants = ['true', 'false', 'null'];
        /** Hook names, as written after 'on'. */
        this.hooks = ['model', 'every_model', 'pre_sample', 'post_sample', 'pre_decode', 'image', 'final_image', 'raw'];
        /** Hook descriptions, for autocomplete. */
        this.hookDocs = {
            model: 'After the base model loads, before prompts',
            every_model: 'Inside every model load ($load.type)',
            pre_sample: 'Right before the main sampler',
            post_sample: 'Right after the main sampler',
            pre_decode: 'Before the main VAE decode',
            image: 'Right after the main decode',
            final_image: 'Right before the final save',
            raw: 'The finished workflow (top-level code runs here)'
        };
        /** Slot names, without '@'. */
        this.slots = ['model', 'clip', 'vae', 'positive', 'negative', 'latent', 'image', 'audio', 'sampled', 'media', 'init_image', 'mask'];
        /** Built-in variable names, without '$'. */
        this.builtins = ['seed', 'steps', 'cfg', 'width', 'height', 'prompt', 'negative', 'features', 'model.name', 'model.class', 'model.compat', 'load.type', 'param.', 'in', 'prev'];
        /** Built-in function names. */
        this.functions = ['min', 'max', 'round', 'floor', 'ceil', 'abs', 'int', 'float', 'str', 'lower', 'upper', 'exists', 'count', 'model', 'has_model', 'has_node', 'id'];
        /** Slots each hook can read / write, for autocomplete descriptions. */
        this.hookSlotDocs = {
            model: 'read/write: @model @clip @vae (the base model, after its LoRAs)',
            every_model: 'read/write: @model @clip @vae for each model load; $load.type says which ("Base", "Refiner", ...)',
            pre_sample: 'read: @model @clip @vae @positive @negative @latent @init_image @mask\nwrite: @model @positive @negative @latent\n(a @model written here is for the main sampler only)',
            post_sample: 'read: @latent @audio @sampled @model @vae @positive @negative\nwrite: @latent @audio',
            pre_decode: 'read: @latent @audio @sampled @vae\nwrite: @latent @audio @vae',
            image: 'read: @image @audio @sampled @vae @init_image @mask\nwrite: @image @audio',
            final_image: 'read: @media @image @audio @sampled @vae\nwrite: @media @image @audio',
            raw: 'No slots: works on the finished workflow, after all of Swarm\'s steps (top-level statements also run here)'
        };
        /** Autocomplete descriptions for keywords. */
        this.keywordDocs = {
            on: 'on <hook>:  run the block at a point in Swarm\'s build (model, pre_sample, image, raw, ...)',
            set: 'set Node { a: 1, b: 2 }\nChanges several inputs on every matching node. A single input is written Node.input = value; null removes an input.',
            reroute: 'reroute old -> new\nEverything that used output "old" now uses "new" instead.\nIn "on" blocks, not an output a slot holds: write the slot instead (@slot = ..., or splice after @slot:).',
            splice: 'splice Node.output:   or   splice Node.input:   or   splice @slot:\nInserts a chain of nodes after an output (or a whole node) or before an input; "after"/"before" can be written to be explicit.\nAfter a slot, the chain builds on its value and its end becomes the slot (nodes already using the old value keep it). Lines use $in (original) and $prev (previous line).',
            remove: 'remove Node\nDeletes nodes (only if nothing still uses them).\nIn "on" blocks other than "on raw", only nodes this script made with "new" and hasn\'t put in a slot.',
            bypass: 'bypass Node   or   bypass Node.input\nDeletes nodes, connecting their users straight to their matching input (or the given one).\nIn "on" blocks other than "on raw", only nodes this script made with "new" and hasn\'t put in a slot.',
            save: 'save value [as "label"]\nAdds an extra output image (latents are decoded).',
            if: 'if condition:  (elif / else optional)\nTop-level conditions can only use $ built-ins; inside an "on" block they can test nodes too.',
            elif: 'elif condition:  another branch of the "if" above',
            else: 'else:  runs when no "if"/"elif" branch matched',
            for: 'for name in Node:\nRuns the block once per matching node (collected before the first pass).',
            require: 'require node "Class", ... from "https://github.com/owner/repo"\nrequire model_class "minimax-h3", ...   (the model families the script is for)\nrequire expression\nStops early with a clear message if something is missing or the selected model is the wrong kind.',
            log: 'log value\nWrites to the server log and the editor messages. Nodes are written as their JSON: log VAEDecode, or log * for the whole workflow.',
            fail: 'fail "message"\nStops the generation with that error.',
            param: 'param name = default   (optionally: between low and high, in [choice, ...], or in Node.input for the choices of that node\'s dropdown)\nA setting for this script, shown as a control with the script in the FlyPatch group. A comment at the end of the line becomes its description. Top level only.',
            between: 'param name = 0.5 between 0 and 1:  the allowed range (shown as a slider)',
            branch: 'name = branch value:   or   @slot = branch value:\nThe block changes copies of the nodes the value is built from; the result is the value\'s copy. The workflow itself stays as it was (nodes the block leaves alone, like loaders, are shared), and so does Swarm\'s current data.',
            and: 'both sides true', or: 'either side true', not: 'negates the value',
            in: 'for name in Node:\nIn a selector filter: Node(in @model) finds nodes in its chain (it, or anything it is built on, at any depth)',
            after: 'splice after Node.output:  replace everything that used that output (splice after @slot: writes the slot)',
            before: 'splice before Node.input:  only that input gets the chain',
            as: 'save value as "label"',
            first: 'Node[first]: Swarm\'s first such node, in the order it built the graph (positions ignore patch-created nodes and don\'t shift when the patch removes some)',
            last: 'Node[last]: Swarm\'s last such node',
            new: 'new Class { input: value, ... }  creates a node (inputs left out take their defaults).\nIn a selector filter: Node(new) finds nodes this patch created (Node(new)[0] counts those); Node(not new) Swarm\'s own.',
            has: 'Node(has input): only nodes that have that input set',
            from: 'Node(from Other): only nodes that take an input from Other',
            to: 'Node(to Other): only nodes that feed into Other',
            true: 'boolean true', false: 'boolean false', null: 'no value; assigning null to an input removes it'
        };
        /** Autocomplete descriptions for slots. */
        this.slotDocs = {
            model: 'The current model (MODEL). Write it in "on model"/"on every_model" to patch it for everything, or in "on pre_sample" for the main sampler only.',
            clip: 'The current text encoder (CLIP). Writable in "on model"/"on every_model".',
            vae: 'The current VAE. Writable in "on model", "on every_model", "on pre_decode".',
            positive: 'Positive prompt conditioning going into the main sampler (CONDITIONING). Writable in "on pre_sample".',
            negative: 'Negative prompt conditioning going into the main sampler (CONDITIONING). Writable in "on pre_sample".',
            latent: 'The current media as a LATENT (an image is encoded with @vae). Writable in pre_sample, post_sample, pre_decode.',
            image: 'The current media as an IMAGE (a latent is decoded with @vae). Writable in "on image", "on final_image".',
            audio: 'The audio that goes with the current video (an audio latent before the decode, audio after it), or null. For joint audio-video latents (eg MiniMax H3) it\'s the audio part, @latent the video part; writing one keeps the other. Readable and writable from post_sample on.',
            sampled: 'The latent the main sampler returned, read like @latent (read-only). @latent == @sampled tells whether a script changed the latents since. Readable from post_sample on.',
            media: 'The current media as-is, never converted (image, video, latent, ...). Writable in "on final_image".',
            init_image: 'The user\'s init image (read-only, null if none). Readable in pre_sample and image.',
            mask: 'The user\'s mask (read-only, null if none). Readable in pre_sample and image.'
        };
        /** Autocomplete descriptions for built-ins. */
        this.builtinDocs = {
            'seed': 'The generation seed (integer)',
            'steps': 'The step count',
            'cfg': 'The CFG scale',
            'width': 'The output width in pixels',
            'height': 'The output height in pixels',
            'prompt': 'The positive prompt text',
            'negative': 'The negative prompt text',
            'features': 'The backend\'s feature flags (a list of strings)',
            'model.name': 'The main model file, eg "Flux/flux1-dev.safetensors"',
            'model.class': 'The main model\'s architecture ID, eg "flux-1-dev", "stable-diffusion-xl-v1-base"',
            'model.compat': 'The main model\'s family, eg "flux-1", "stable-diffusion-xl-v1". Best for "is this any Flux model" checks.',
            'load.type': 'In "on every_model": which model is loading ("Base", "Refiner", "Video", ...)',
            'param.': 'Any Swarm parameter by ID, eg $param.refinerupscale, $param.loras (null if not set)',
            'in': 'In a splice block: the original value being spliced',
            'prev': 'In a splice block: the previous line\'s result ($in on the first line)'
        };
        /** Autocomplete descriptions (with signatures) for functions. */
        this.functionDocs = {
            min: 'min(a, b, ...): the smallest number',
            max: 'max(a, b, ...): the largest number',
            round: 'round(x) or round(x, digits): rounded (integer without digits)',
            floor: 'floor(x): rounded down to an integer',
            ceil: 'ceil(x): rounded up to an integer',
            abs: 'abs(x): absolute value',
            int: 'int(x): convert to an integer (truncates)',
            float: 'float(x): convert to a number',
            str: 'str(x): convert to text',
            lower: 'lower(s): lowercase text',
            upper: 'upper(s): uppercase text',
            exists: 'exists(Node): true if any node matches (never errors)',
            count: 'count(Node): how many nodes match; count(*) counts all',
            model: 'model("name", folder: "loras", any: true, from: "https://...")\nFinds the exact model file ComfyUI expects from a loose name, path or *glob*. Inside a node input it searches that input\'s dropdown; elsewhere pass folder:.\nA list (["full_name_bf16", "full_name*"]) tries each name in order. from: says where to get it: missing models are listed with that link (and a Download button for a direct file link with folder:).',
            has_model: 'has_model("name", folder: "..."): true if model() would find exactly one match (never errors)',
            has_node: 'has_node("Class"): true if that node class is installed',
            id: 'id(9): the node with that exact ID (escape hatch; IDs change between generations)'
        };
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
                html += `<span class="flypatch-${token.type}">${escapeHtmlNoBr(token.text)}</span>`;
            }
        }
        return html;
    }

    /** True if the text can be written bare in a script (as a class, input or output name); otherwise it needs quotes. */
    isPlainName(text) {
        return /^[A-Za-z_]\w*$/.test(text);
    }

    /** A class, input or output name as written in a script: bare when it's a plain name, otherwise as a quoted string. */
    nameText(name) {
        return this.isPlainName(name) ? name : JSON.stringify(`${name}`);
    }
}

flyPatchSyntax = new FlyPatchSyntax();

/** Shared behavior of the editor's small popups (snippet menu, node picker, autocomplete): showing and hiding, placement, and list keys. */
class FlyPatchPopup {
    /**
     * @param elem The popup element. It starts hidden.
     * @param host Element to put it in (inside the editor's modal, so Bootstrap's focus trap doesn't fight it).
     */
    constructor(elem, host) {
        /** The popup element. */
        this.elem = elem;
        this.elem.style.display = 'none';
        host.appendChild(elem);
        /** Index of the highlighted item, for popups that show a list. */
        this.selected = 0;
        // Escape closes it, before anything else (eg the editor) sees the key.
        document.addEventListener('keydown', e => {
            if (e.key == 'Escape' && this.isOpen()) {
                e.preventDefault();
                e.stopPropagation();
                this.close();
            }
        }, true);
    }

    /** True if showing. */
    isOpen() {
        return this.elem.style.display != 'none';
    }

    /** Hides the popup. */
    close() {
        this.elem.style.display = 'none';
    }

    /** Makes a mouse press anywhere outside the popup close it, except on elements matching keepSelector (eg the button that opens it). */
    closeOnOutsideClick(keepSelector) {
        document.addEventListener('mousedown', e => {
            if (this.isOpen() && !this.elem.contains(e.target) && !e.target.closest(keepSelector)) {
                this.close();
            }
        });
    }

    /** For ArrowUp/ArrowDown: moves the highlight through a list of the given length (wrapping around) and returns true. Returns false for other keys. */
    moveSelection(e, count) {
        if (e.key != 'ArrowDown' && e.key != 'ArrowUp') {
            return false;
        }
        e.preventDefault();
        if (count > 0) {
            this.selected = (this.selected + (e.key == 'ArrowDown' ? 1 : count - 1)) % count;
        }
        return true;
    }

    /** HTML for a dialog's header bar (see flypatch.css): its title and a close button (class flypatch-dialog-x) to bind. */
    static dialogHeadHtml(title) {
        return `<div class="flypatch-row flypatch-bar"><span class="flypatch-title flypatch-grow">${escapeHtmlNoBr(title)}</span><button class="flypatch-icon-button flypatch-dialog-x" title="Close (Esc)"><svg viewBox="0 0 24 24" width="16" height="16" aria-hidden="true"><path fill="currentColor" d="M19 6.41 17.59 5 12 10.59 6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 12 13.41 17.59 19 19 17.59 13.41 12z"/></svg></button></div>`;
    }

    /** Places a fixed-position popup below (or above, if there's no room) an anchor element, kept inside the window. */
    static placeNear(elem, anchor, preferAbove = false) {
        let rect = anchor.getBoundingClientRect();
        let width = elem.offsetWidth;
        let height = elem.offsetHeight;
        let left = Math.min(rect.right - width, window.innerWidth - width - 8);
        left = Math.max(8, left);
        let below = rect.bottom + 4;
        let above = rect.top - height - 4;
        let top = preferAbove ? (above >= 8 ? above : below) : (below + height <= window.innerHeight - 8 ? below : above);
        top = Math.max(8, Math.min(top, window.innerHeight - height - 8));
        elem.style.left = `${left}px`;
        elem.style.top = `${top}px`;
    }
}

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
        this.resizeObserver = new ResizeObserver(() => this.syncStyle());
        this.resizeObserver.observe(textarea);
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
        /** Indentation unit. Always a tab: scripts indented with spaces are converted when loaded or pasted (see tabsForSpaces). */
        this.indent = '\t';
        textarea.addEventListener('keydown', e => this.onKeyDown(e));
        textarea.addEventListener('paste', e => this.onPaste(e));
    }

    /**
     * Converts a script's space indentation to tabs. The script's own indent width (its smallest top-level space indentation, usually 4) becomes one tab;
     * a remainder narrower than that stays as spaces. Only whitespace between tokens changes, so text inside strings (eg '"""' blocks) is kept as it is.
     */
    static tabsForSpaces(text) {
        let tokens = flyPatchSyntax.tokenize(text);
        let runs = [];
        let depth = 0;
        for (let i = 0; i < tokens.length; i++) {
            let token = tokens[i];
            if (token.type == 'punct' && '{(['.includes(token.text)) {
                depth++;
            }
            else if (token.type == 'punct' && '})]'.includes(token.text)) {
                depth = Math.max(0, depth - 1);
            }
            else if (token.type == 'space' && (token.start == 0 || token.text.includes('\n'))) {
                runs.push({ index: i, topLevel: depth == 0, fromStart: token.start == 0 });
            }
        }
        let unit = 0;
        for (let run of runs) {
            let text = tokens[run.index].text;
            let indent = run.fromStart ? text : text.substring(text.lastIndexOf('\n') + 1);
            if (run.topLevel && indent.length > 0 && /^ +$/.test(indent) && (unit == 0 || indent.length < unit)) {
                unit = indent.length;
            }
        }
        if (unit == 0) {
            return text;
        }
        let convert = indent => {
            if (!indent.includes(' ')) {
                return indent;
            }
            let columns = 0;
            for (let c of indent) {
                columns += c == '\t' ? unit : 1;
            }
            return '\t'.repeat(Math.floor(columns / unit)) + ' '.repeat(columns % unit);
        };
        for (let run of runs) {
            let token = tokens[run.index];
            token.text = run.fromStart ? token.text.replace(/^[ \t]*/, convert) : token.text.replace(/\n[ \t]*/g, m => '\n' + convert(m.substring(1)));
        }
        return tokens.map(t => t.text).join('');
    }

    /** Pastes text with its space indentation turned into tabs. */
    onPaste(e) {
        let text = e.clipboardData ? e.clipboardData.getData('text/plain') : '';
        if (!text || !/^ +\S/m.test(text)) {
            return;
        }
        e.preventDefault();
        this.insertText(FlyPatchCodeKeys.tabsForSpaces(text.replace(/\r\n?/g, '\n')));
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
            let indent = this.indent;
            for (let line of lines) {
                if (e.shiftKey) {
                    changed.push(line.replace(/^(\t| {1,4})/, ''));
                }
                else {
                    changed.push(indent + line);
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
