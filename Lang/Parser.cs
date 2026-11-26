using FlyPatch.Runtime;

namespace FlyPatch.Lang;

/// <summary>Recursive-descent parser that turns FlyPatch tokens into a <see cref="Script"/>.</summary>
public class Parser
{
    /// <summary>Hook names as written after 'on'.</summary>
    public static readonly Dictionary<string, HookKind> HookNames = new()
    {
        ["model"] = HookKind.Model,
        ["every_model"] = HookKind.EveryModel,
        ["pre_sample"] = HookKind.PreSample,
        ["post_sample"] = HookKind.PostSample,
        ["pre_decode"] = HookKind.PreDecode,
        ["image"] = HookKind.Image,
        ["final_image"] = HookKind.FinalImage,
        ["raw"] = HookKind.Raw
    };

    /// <summary>Built-in function names (an identifier followed by '(' is a call rather than a selector filter).</summary>
    public static readonly HashSet<string> Functions = ["min", "max", "round", "floor", "ceil", "abs", "int", "float", "str", "lower", "upper", "exists", "count", "model", "has_model", "has_node"];

    /// <summary>Words that can never be variable names or bare class names.</summary>
    public static readonly HashSet<string> Reserved = ["and", "or", "not", "true", "false", "null", "in", "elif", "else"];

    /// <summary>Tokens being parsed.</summary>
    public List<Token> Tokens;

    /// <summary>Current token index.</summary>
    public int Index = 0;

    /// <summary>True while parsing inside a selector filter, enabling 'from', 'to', 'has' and 'new'.</summary>
    public bool InFilter = false;

    /// <summary>Deepest nesting of expressions and blocks allowed, so a pathological script can't overflow the stack (which would end the whole server process).</summary>
    public const int MaxNesting = 100;

    /// <summary>Current nesting depth of expressions and blocks.</summary>
    public int Nesting = 0;

    /// <summary>Enters one nesting level, failing past <see cref="MaxNesting"/>. Each call is followed by 'Nesting--' once the nested part is parsed (an error ends the whole parse, so it needs no cleanup).</summary>
    public void EnterNesting()
    {
        Nesting++;
        if (Nesting > MaxNesting)
        {
            throw Error(Peek, $"nested too deeply (more than {MaxNesting} levels)");
        }
    }

    /// <summary>Parses the given source into a script.</summary>
    public static Script ParseSource(string source)
    {
        Lexer lexer = new(source);
        Parser parser = new() { Tokens = lexer.Lex() };
        Script script = new() { SourceLines = lexer.Source.Split('\n') };
        script.Statements = parser.ParseStatements(false);
        return script;
    }

    #region Token helpers

    /// <summary>The current token.</summary>
    public Token Peek => Tokens[Index];

    /// <summary>The token after the current one (or EOF).</summary>
    public Token PeekNext => Tokens[Math.Min(Index + 1, Tokens.Count - 1)];

    /// <summary>Consumes and returns the current token.</summary>
    public Token Next()
    {
        Token tok = Tokens[Index];
        if (Index < Tokens.Count - 1)
        {
            Index++;
        }
        return tok;
    }

    /// <summary>Throws a parse error at the given token.</summary>
    public static FlyPatchException Error(Token tok, string message)
    {
        return new FlyPatchException(message, tok.Line, tok.Col);
    }

    /// <summary>Consumes the given operator, or throws.</summary>
    public Token ExpectOp(string op, string context)
    {
        if (!Peek.IsOp(op))
        {
            throw Error(Peek, $"expected '{op}' {context}, got {Peek.Describe()}");
        }
        return Next();
    }

    /// <summary>Consumes an identifier or string (for names that may need quoting), or throws.</summary>
    public string ExpectName(string what)
    {
        if (Peek.Type == TokenType.Ident || Peek.Type == TokenType.String)
        {
            return Next().Text;
        }
        throw Error(Peek, $"expected {what}, got {Peek.Describe()}");
    }

    /// <summary>Consumes the end of a statement.</summary>
    public void ExpectStatementEnd()
    {
        if (Peek.Type == TokenType.Newline)
        {
            Next();
            return;
        }
        if (Peek.Type == TokenType.EOF || Peek.Type == TokenType.Dedent)
        {
            return;
        }
        throw Error(Peek, $"unexpected {Peek.Describe()} (expected end of line)");
    }

    #endregion

    #region Statements

    /// <summary>Parses statements until the end of the current block (or the script).</summary>
    public List<Stmt> ParseStatements(bool inBlock)
    {
        List<Stmt> result = [];
        while (true)
        {
            Token tok = Peek;
            if (tok.Type == TokenType.EOF)
            {
                if (inBlock)
                {
                    return result;
                }
                return result;
            }
            if (tok.Type == TokenType.Dedent)
            {
                if (!inBlock)
                {
                    throw Error(tok, "unexpected dedent");
                }
                Next();
                return result;
            }
            if (tok.Type == TokenType.Newline)
            {
                Next();
                continue;
            }
            if (tok.Type == TokenType.Indent)
            {
                throw Error(tok, "unexpected indentation (only lines ending in ':' open a block)");
            }
            Stmt stmt = ParseStatement();
            if (inBlock && stmt is ParamStmt)
            {
                throw Error(tok, $"'{tok.Text}' only works at the top level of a script, not inside a block");
            }
            result.Add(stmt);
        }
    }

    /// <summary>Parses a 'param' value: a number (optionally negative), string or boolean literal.</summary>
    public FlyValue ParseParamLiteral(string what)
    {
        Token tok = Next();
        bool negative = false;
        if (tok.IsOp("-") && (Peek.Type == TokenType.Int || Peek.Type == TokenType.Float))
        {
            negative = true;
            tok = Next();
        }
        switch (tok.Type)
        {
            case TokenType.Int:
                return FlyValue.FromInt(negative ? -tok.IntValue : tok.IntValue);
            case TokenType.Float:
                return FlyValue.FromFloat(negative ? -tok.FloatValue : tok.FloatValue);
            case TokenType.String when !negative:
                return FlyValue.FromString(tok.Text);
            case TokenType.Ident when !negative && (tok.Text == "true" || tok.Text == "false"):
                return FlyValue.FromBool(tok.Text == "true");
        }
        throw Error(tok, $"expected {what} (a number, string, true or false), got {tok.Describe()}");
    }

    /// <summary>Parses a node class or input name in 'in Node.input' of a 'param': a bare name, or any name in quotes.</summary>
    public string ParseParamChoicesName(string what)
    {
        Token tok = Next();
        bool isName = tok.Type == TokenType.Ident && !Reserved.Contains(tok.Text);
        if (!isName && (tok.Type != TokenType.String || string.IsNullOrWhiteSpace(tok.Text)))
        {
            throw Error(tok, $"expected {what}, eg in [\"a\", \"b\"] or in LoraLoader.lora_name, got {tok.Describe()}");
        }
        return tok.Text;
    }

    /// <summary>Parses 'param name = default [between min and max | in [choices] | in Node.input]'.</summary>
    public ParamStmt ParseParam()
    {
        Token paramTok = Next();
        Token nameTok = Next();
        if (Reserved.Contains(nameTok.Text))
        {
            throw Error(nameTok, $"'{nameTok.Text}' is a reserved word and can't be used as a name");
        }
        ExpectOp("=", $"after 'param {nameTok.Text}'");
        ParamStmt param = new() { Line = paramTok.Line, Name = nameTok.Text, Default = ParseParamLiteral("a default value") };
        if (Peek.IsIdent("between"))
        {
            Token between = Next();
            param.Min = ParseParamLiteral("the lowest value");
            if (!Peek.IsIdent("and"))
            {
                throw Error(Peek, $"expected 'and' in 'between low and high', got {Peek.Describe()}");
            }
            Next();
            param.Max = ParseParamLiteral("the highest value");
            if (!param.Default.IsNumber || !param.Min.IsNumber || !param.Max.IsNumber)
            {
                throw Error(between, "'between' needs a number default and number bounds");
            }
            if (param.Min.AsDouble > param.Max.AsDouble || param.Default.AsDouble < param.Min.AsDouble || param.Default.AsDouble > param.Max.AsDouble)
            {
                throw Error(between, $"the default {param.Default.ToDisplay()} must be between {param.Min.ToDisplay()} and {param.Max.ToDisplay()}");
            }
        }
        else if (Peek.IsIdent("in") && !PeekNext.IsOp("["))
        {
            Token inTok = Next();
            param.ChoicesClass = ParseParamChoicesName("a list of choices, or a node input to list the choices of");
            ExpectOp(".", $"and an input name after '{param.ChoicesClass}'");
            param.ChoicesInput = ParseParamChoicesName("an input name");
            if (param.Default.Kind != ValueKind.String)
            {
                throw Error(inTok, $"choices from a node's input need a text default, in quotes, not {param.Default.ToDisplay()}");
            }
        }
        else if (Peek.IsIdent("in"))
        {
            Token inTok = Next();
            ExpectOp("[", "to start the list of choices");
            param.Choices = [];
            while (!Peek.IsOp("]"))
            {
                param.Choices.Add(ParseParamLiteral("a choice"));
                if (!Peek.IsOp(","))
                {
                    break;
                }
                Next();
            }
            ExpectOp("]", "to close the list of choices");
            if (!param.Choices.Any(c => PatchRun.ValuesEqual(c, param.Default)))
            {
                throw Error(inTok, $"the default {param.Default.ToDisplay()} must be one of the choices");
            }
        }
        if (Peek.IsIdent("as"))
        {
            Next();
            Token labelTok = Next();
            if (labelTok.Type != TokenType.String || string.IsNullOrWhiteSpace(labelTok.Text))
            {
                throw Error(labelTok, $"expected the label its control shows after 'as', in quotes, eg as \"Sharpen strength\", got {labelTok.Describe()}");
            }
            param.Label = labelTok.Text;
        }
        ExpectStatementEnd();
        return param;
    }

    /// <summary>Parses a ':' followed by an indented block.</summary>
    public List<Stmt> ParseBlock(string context)
    {
        ExpectOp(":", $"after {context}");
        if (Peek.Type != TokenType.Newline)
        {
            throw Error(Peek, $"expected a new line after '{context}:' (blocks go on the following indented lines)");
        }
        Next();
        if (Peek.Type != TokenType.Indent)
        {
            throw Error(Peek, $"expected an indented block after '{context}:'");
        }
        Next();
        EnterNesting();
        List<Stmt> body = ParseStatements(true);
        Nesting--;
        return body;
    }

    /// <summary>Parses one statement.</summary>
    public Stmt ParseStatement()
    {
        Token tok = Peek;
        int line = tok.Line;
        if (tok.Type == TokenType.At && PeekNext.IsOp("="))
        {
            Next();
            Next();
            Expr value = ParseAssignedValue();
            return new SlotAssignStmt() { Line = line, Slot = tok.Text, Value = value };
        }
        if (tok.Type == TokenType.Ident && PeekNext.IsOp("="))
        {
            if (Reserved.Contains(tok.Text))
            {
                throw Error(tok, $"'{tok.Text}' is a reserved word and can't be used as a name");
            }
            Next();
            Next();
            Expr value = ParseAssignedValue();
            return new AssignStmt() { Line = line, Name = tok.Text, Value = value };
        }
        if (tok.Type == TokenType.Ident)
        {
            if (tok.Text == "param" && PeekNext.Type == TokenType.Ident)
            {
                return ParseParam();
            }
            switch (tok.Text)
            {
                case "on":
                    return ParseOn();
                case "set":
                    return ParseSet();
                case "reroute":
                    {
                        Next();
                        Expr from = ParseExpr();
                        ExpectOp("->", "in 'reroute old -> new'");
                        Expr to = ParseExpr();
                        ExpectStatementEnd();
                        return new RerouteStmt() { Line = line, From = from, To = to };
                    }
                case "splice":
                    return ParseSplice();
                case "remove":
                    {
                        Next();
                        Expr target = ParseExpr();
                        ExpectStatementEnd();
                        return new RemoveStmt() { Line = line, Target = target };
                    }
                case "bypass":
                    {
                        Next();
                        Expr target = ParseExpr();
                        string via = null;
                        // 'bypass Node.input' picks which input passes through.
                        if (target is MemberExpr member && member.Mode != MemberMode.Out && !member.IsIndex)
                        {
                            via = member.Member;
                            target = member.Target;
                        }
                        ExpectStatementEnd();
                        return new BypassStmt() { Line = line, Target = target, Via = via };
                    }
                case "save":
                    {
                        Next();
                        Expr value = ParseExpr();
                        Expr label = null;
                        if (Peek.IsIdent("as"))
                        {
                            Next();
                            label = ParseExpr();
                        }
                        ExpectStatementEnd();
                        return new SaveStmt() { Line = line, Value = value, Label = label };
                    }
                case "if":
                    return ParseIf();
                case "elif":
                case "else":
                    throw Error(tok, $"'{tok.Text}' without a matching 'if'");
                case "for":
                    {
                        Next();
                        if (Peek.Type != TokenType.Ident || Reserved.Contains(Peek.Text))
                        {
                            throw Error(Peek, "expected a loop variable name after 'for'");
                        }
                        string var = Next().Text;
                        if (!Peek.IsIdent("in"))
                        {
                            throw Error(Peek, "expected 'in' in 'for name in Selector:'");
                        }
                        Next();
                        Expr source = ParseExpr();
                        List<Stmt> body = ParseBlock("for");
                        return new ForStmt() { Line = line, Var = var, Source = source, Body = body };
                    }
                case "require":
                    {
                        Next();
                        RequireStmt req = new() { Line = line };
                        if (Peek.IsIdent("model_class") && PeekNext.Type == TokenType.String)
                        {
                            // Plain strings only, so the class can be read without running the script (see NodeSources.FindModelClasses).
                            Next();
                            req.ModelClasses = [];
                            while (true)
                            {
                                Token classTok = Next();
                                if (classTok.Type != TokenType.String || string.IsNullOrWhiteSpace(classTok.Text))
                                {
                                    throw Error(classTok, "expected a model class in quotes, eg require model_class \"minimax-h3\"");
                                }
                                req.ModelClasses.Add(classTok.Text.Trim());
                                if (!Peek.IsOp(","))
                                {
                                    break;
                                }
                                Next();
                            }
                            ExpectStatementEnd();
                            return req;
                        }
                        if (Peek.IsIdent("node") && PeekNext.Type == TokenType.String)
                        {
                            Next();
                            req.Nodes = true;
                        }
                        req.Items.Add(ParseExpr());
                        while (Peek.IsOp(","))
                        {
                            Next();
                            req.Items.Add(ParseExpr());
                        }
                        if (req.Nodes && Peek.IsIdent("from"))
                        {
                            Next();
                            Token sourceTok = Next();
                            string source = sourceTok.Type == TokenType.String ? NodeSources.CleanRepoUrl(sourceTok.Text) : null;
                            if (source is null)
                            {
                                throw Error(sourceTok, "expected the node pack's repository after 'from', as an https URL in quotes, eg from \"https://github.com/owner/repo\"");
                            }
                            req.Source = source;
                        }
                        ExpectStatementEnd();
                        return req;
                    }
                case "log":
                    {
                        Next();
                        Expr msg = ParseExpr();
                        ExpectStatementEnd();
                        return new LogStmt() { Line = line, Message = msg };
                    }
                case "fail":
                    {
                        Next();
                        Expr msg = ParseExpr();
                        ExpectStatementEnd();
                        return new FailStmt() { Line = line, Message = msg };
                    }
            }
        }
        Expr expr = ParseExpr();
        if (Peek.IsOp("="))
        {
            // 'Node.input = value' sets one input on every matching node.
            Token eq = Next();
            if (expr is not MemberExpr member || member.Mode == MemberMode.Out || member.IsIndex)
            {
                throw Error(eq, "only names ('name = value'), slots ('@slot = value') and node inputs ('Node.input = value') can be assigned");
            }
            Expr value = ParseExpr();
            ExpectStatementEnd();
            return new SetStmt() { Line = line, Target = member.Target, Fields = [new FieldAssign() { Name = member.Member, Value = value, Line = eq.Line }] };
        }
        ExpectStatementEnd();
        return new ExprStmt() { Line = line, Value = expr };
    }

    /// <summary>
    /// Parses the value of an assignment, through the end of the statement: an expression, or 'branch value:' with its block. 'branch' is only
    /// special there and followed by a value, so a variable named 'branch' still works.
    /// </summary>
    public Expr ParseAssignedValue()
    {
        Token start = Peek;
        if (start.IsIdent("branch") && (PeekNext.Type is TokenType.At or TokenType.String || (PeekNext.Type == TokenType.Ident && !Reserved.Contains(PeekNext.Text))))
        {
            Next();
            Expr source = ParseExpr();
            List<Stmt> body = ParseBlock("branch");
            return new BranchExpr() { Line = start.Line, Col = start.Col, Source = source, Body = body };
        }
        Expr value = ParseExpr();
        ExpectStatementEnd();
        return value;
    }

    /// <summary>Parses 'on hook:'.</summary>
    public Stmt ParseOn()
    {
        Token onTok = Next();
        Token hookTok = Peek;
        if (hookTok.Type != TokenType.Ident || !HookNames.TryGetValue(hookTok.Text, out HookKind hook))
        {
            throw Error(hookTok, $"unknown hook {hookTok.Describe()}; valid hooks are: {string.Join(", ", HookNames.Keys)}");
        }
        Next();
        List<Stmt> body = ParseBlock($"on {hookTok.Text}");
        return new OnStmt() { Line = onTok.Line, Hook = hook, Body = body };
    }

    /// <summary>Parses 'set X { a: 1, b: 2 }' (several inputs at once; a single input is written 'X.a = 1').</summary>
    public Stmt ParseSet()
    {
        Token setTok = Next();
        Expr target = ParsePostfix(false);
        if (Peek.IsOp("{"))
        {
            List<FieldAssign> fields = ParseFieldList();
            ExpectStatementEnd();
            return new SetStmt() { Line = setTok.Line, Target = target, Fields = fields };
        }
        if (target is MemberExpr member && Peek.IsOp("="))
        {
            throw Error(setTok, $"'set' takes a block of inputs: 'set Node {{ a: 1, b: 2 }}'. A single input is written 'Node.{member.Member} = value'");
        }
        throw Error(Peek, "expected 'set Node { input: value, ... }'");
    }

    /// <summary>Parses a 'Node.input' target, as used by splice-before.</summary>
    public MemberExpr ParseInputTarget(string context)
    {
        Token start = Peek;
        Expr target = ParsePostfix(false);
        if (target is not MemberExpr member || member.Mode == MemberMode.Out || member.IsIndex)
        {
            throw Error(start, $"expected 'Node.input' after '{context}'");
        }
        return member;
    }

    /// <summary>Parses 'splice after X:' or 'splice before X.input:'.</summary>
    public Stmt ParseSplice()
    {
        Token spliceTok = Next();
        SpliceStmt result = new() { Line = spliceTok.Line };
        if (Peek.IsIdent("after") && !PeekNext.IsOp(":"))
        {
            Next();
            result.Direction = SpliceDirection.After;
            result.Target = ParseExpr();
        }
        else if (Peek.IsIdent("before") && !PeekNext.IsOp(":"))
        {
            Next();
            MemberExpr member = ParseInputTarget("splice before");
            result.Direction = SpliceDirection.Before;
            result.Target = member.Target;
            result.Input = member.Member;
        }
        else
        {
            // No direction given: decided when the patch runs, from whether the target is an input or an output.
            result.Direction = SpliceDirection.Auto;
            result.Target = ParseExpr();
        }
        result.Body = ParseBlock("splice");
        foreach (Stmt stmt in result.Body)
        {
            if (stmt is not AssignStmt && stmt is not ExprStmt)
            {
                throw new FlyPatchException("splice blocks may only contain node lines ('Class { ... }' or 'name = Class { ... }')", stmt.Line, 0);
            }
        }
        return result;
    }

    /// <summary>Parses an if/elif/else chain.</summary>
    public Stmt ParseIf()
    {
        Token ifTok = Next();
        IfStmt result = new() { Line = ifTok.Line };
        Expr cond = ParseExpr();
        result.Branches.Add(new IfBranch() { Condition = cond, Body = ParseBlock("if") });
        while (true)
        {
            if (Peek.IsIdent("elif"))
            {
                Next();
                Expr elifCond = ParseExpr();
                result.Branches.Add(new IfBranch() { Condition = elifCond, Body = ParseBlock("elif") });
                continue;
            }
            if (Peek.IsIdent("else"))
            {
                Next();
                result.Else = ParseBlock("else");
            }
            break;
        }
        return result;
    }

    #endregion

    #region Expressions

    /// <summary>Parses a full expression.</summary>
    public Expr ParseExpr()
    {
        EnterNesting();
        Expr result = ParseOr();
        Nesting--;
        return result;
    }

    /// <summary>Parses 'or'.</summary>
    public Expr ParseOr()
    {
        Expr left = ParseAnd();
        while (Peek.IsIdent("or"))
        {
            Token op = Next();
            Expr right = ParseAnd();
            left = new BinaryExpr() { Op = "or", Left = left, Right = right, Line = op.Line, Col = op.Col };
        }
        return left;
    }

    /// <summary>Parses 'and'.</summary>
    public Expr ParseAnd()
    {
        Expr left = ParseNot();
        while (Peek.IsIdent("and"))
        {
            Token op = Next();
            Expr right = ParseNot();
            left = new BinaryExpr() { Op = "and", Left = left, Right = right, Line = op.Line, Col = op.Col };
        }
        return left;
    }

    /// <summary>Parses 'not'.</summary>
    public Expr ParseNot()
    {
        if (Peek.IsIdent("not"))
        {
            Token op = Next();
            EnterNesting();
            Expr operand = ParseNot();
            Nesting--;
            return new UnaryExpr() { Op = "not", Operand = operand, Line = op.Line, Col = op.Col };
        }
        return ParseComparison();
    }

    /// <summary>Comparison operators.</summary>
    public static readonly HashSet<string> ComparisonOps = ["==", "!=", "<", "<=", ">", ">=", "~", "~="];

    /// <summary>Parses a (non-chained) comparison.</summary>
    public Expr ParseComparison()
    {
        Expr left = ParseAdditive();
        if (Peek.Type == TokenType.Op && ComparisonOps.Contains(Peek.Text))
        {
            Token op = Next();
            Expr right = ParseAdditive();
            return new BinaryExpr() { Op = op.Text, Left = left, Right = right, Line = op.Line, Col = op.Col };
        }
        return left;
    }

    /// <summary>Parses '+' and '-'.</summary>
    public Expr ParseAdditive()
    {
        Expr left = ParseMultiplicative();
        while (Peek.IsOp("+") || Peek.IsOp("-"))
        {
            Token op = Next();
            Expr right = ParseMultiplicative();
            left = new BinaryExpr() { Op = op.Text, Left = left, Right = right, Line = op.Line, Col = op.Col };
        }
        return left;
    }

    /// <summary>Parses '*', '/', '//' and '%'.</summary>
    public Expr ParseMultiplicative()
    {
        Expr left = ParseUnary();
        while (Peek.IsOp("*") || Peek.IsOp("/") || Peek.IsOp("//") || Peek.IsOp("%"))
        {
            Token op = Next();
            Expr right = ParseUnary();
            left = new BinaryExpr() { Op = op.Text, Left = left, Right = right, Line = op.Line, Col = op.Col };
        }
        return left;
    }

    /// <summary>Parses unary minus.</summary>
    public Expr ParseUnary()
    {
        if (Peek.IsOp("-"))
        {
            Token op = Next();
            EnterNesting();
            Expr operand = ParseUnary();
            Nesting--;
            if (operand is LiteralExpr lit && lit.Value.Kind == ValueKind.Int)
            {
                return new LiteralExpr() { Value = FlyValue.FromInt(-lit.Value.IntValue), Line = op.Line, Col = op.Col };
            }
            if (operand is LiteralExpr flit && flit.Value.Kind == ValueKind.Float)
            {
                return new LiteralExpr() { Value = FlyValue.FromFloat(-flit.Value.FloatValue), Line = op.Line, Col = op.Col };
            }
            return new UnaryExpr() { Op = "-", Operand = operand, Line = op.Line, Col = op.Col };
        }
        return ParsePostfix(true);
    }

    /// <summary>Parses a primary expression followed by any '.member' accesses.</summary>
    public Expr ParsePostfix(bool allowNodeLiteral)
    {
        Expr expr = ParsePrimary(allowNodeLiteral);
        while (Peek.IsOp("."))
        {
            Token dot = Next();
            MemberMode mode = MemberMode.Auto;
            if ((Peek.IsIdent("out") || Peek.IsIdent("in")) && PeekNext.IsOp("."))
            {
                mode = Peek.Text == "out" ? MemberMode.Out : MemberMode.In;
                Next();
                Next();
            }
            Token member = Peek;
            if (member.Type == TokenType.Int)
            {
                Next();
                expr = new MemberExpr() { Target = expr, Member = member.Text, IsIndex = true, Mode = mode, Line = dot.Line, Col = dot.Col };
            }
            else if (member.Type == TokenType.Ident || member.Type == TokenType.String)
            {
                Next();
                expr = new MemberExpr() { Target = expr, Member = member.Text, Mode = mode, Line = dot.Line, Col = dot.Col };
            }
            else
            {
                throw Error(member, $"expected a name or output index after '.', got {member.Describe()}");
            }
        }
        return expr;
    }

    /// <summary>Parses a primary expression.</summary>
    public Expr ParsePrimary(bool allowNodeLiteral)
    {
        Token tok = Peek;
        switch (tok.Type)
        {
            case TokenType.Int:
                Next();
                return new LiteralExpr() { Value = FlyValue.FromInt(tok.IntValue), Line = tok.Line, Col = tok.Col };
            case TokenType.Float:
                Next();
                return new LiteralExpr() { Value = FlyValue.FromFloat(tok.FloatValue), Line = tok.Line, Col = tok.Col };
            case TokenType.Dollar:
                Next();
                return new BuiltinExpr() { Name = tok.Text, Line = tok.Line, Col = tok.Col };
            case TokenType.At:
                Next();
                return new SlotExpr() { Name = tok.Text, Line = tok.Line, Col = tok.Col };
            case TokenType.String:
                {
                    Next();
                    if (allowNodeLiteral && Peek.IsOp("{"))
                    {
                        throw BareLiteralError(tok, $"\"{tok.Text}\"");
                    }
                    if (Peek.IsOp(".") || (!Peek.SpaceBefore && (Peek.IsOp("(") || Peek.IsOp("[") || Peek.IsOp("?"))) || Peek.IsOp("|"))
                    {
                        SelectorExpr sel = new() { Classes = [tok.Text], Line = tok.Line, Col = tok.Col };
                        ParseSelectorSuffixes(sel);
                        return Ended(sel);
                    }
                    return new LiteralExpr() { Value = FlyValue.FromString(tok.Text), Line = tok.Line, Col = tok.Col };
                }
            case TokenType.Op:
                if (tok.Text == "(")
                {
                    Next();
                    Expr inner = ParseExpr();
                    ExpectOp(")", "to close '('");
                    return inner;
                }
                if (tok.Text == "{")
                {
                    // An object value, eg box: { x: 0, y: 0, width: 512, height: 512 }. (Node inputs use 'new Class { ... }' and 'set Node { ... }'.)
                    return new ObjectExpr() { Fields = ParseFieldList(), Line = tok.Line, Col = tok.Col };
                }
                if (tok.Text == "[")
                {
                    Next();
                    ListExpr list = new() { Line = tok.Line, Col = tok.Col };
                    while (!Peek.IsOp("]"))
                    {
                        list.Items.Add(ParseExpr());
                        if (!Peek.IsOp(","))
                        {
                            break;
                        }
                        Next();
                    }
                    ExpectOp("]", "to close the list");
                    return list;
                }
                if (tok.Text == "*")
                {
                    Next();
                    SelectorExpr sel = new() { Classes = ["*"], Line = tok.Line, Col = tok.Col };
                    ParseSelectorSuffixes(sel);
                    return Ended(sel);
                }
                break;
            case TokenType.Ident:
                return ParseIdentPrimary(allowNodeLiteral);
        }
        throw Error(tok, $"expected a value, got {tok.Describe()}");
    }

    /// <summary>Parses a primary that starts with an identifier.</summary>
    public Expr ParseIdentPrimary(bool allowNodeLiteral)
    {
        Token tok = Next();
        string name = tok.Text;
        switch (name)
        {
            case "true":
                return new LiteralExpr() { Value = FlyValue.True, Line = tok.Line, Col = tok.Col };
            case "false":
                return new LiteralExpr() { Value = FlyValue.False, Line = tok.Line, Col = tok.Col };
            case "null":
                return new LiteralExpr() { Value = FlyValue.Null, Line = tok.Line, Col = tok.Col };
        }
        if (InFilter)
        {
            if (name == "new")
            {
                return new NewFilterExpr() { Line = tok.Line, Col = tok.Col };
            }
            if (name == "has")
            {
                string input = ExpectName("an input name after 'has'");
                return new HasFilterExpr() { Input = input, Line = tok.Line, Col = tok.Col };
            }
            if (name == "from" || name == "to" || name == "in")
            {
                bool oldFilter = InFilter;
                InFilter = false;
                Expr sel = ParsePostfix(false);
                InFilter = oldFilter;
                return name switch
                {
                    "from" => new FromFilterExpr() { Source = sel, Line = tok.Line, Col = tok.Col },
                    "to" => new ToFilterExpr() { Dest = sel, Line = tok.Line, Col = tok.Col },
                    _ => new InFilterExpr() { Target = sel, Line = tok.Line, Col = tok.Col }
                };
            }
        }
        if (Reserved.Contains(name))
        {
            throw Error(tok, $"unexpected '{name}'");
        }
        if (name == "id" && Peek.IsOp("(") && !Peek.SpaceBefore)
        {
            Next();
            Token idTok = Next();
            if (idTok.Type != TokenType.Int && idTok.Type != TokenType.String)
            {
                throw Error(idTok, "expected a node ID inside 'id(...)'");
            }
            ExpectOp(")", "to close 'id('");
            SelectorExpr sel = new() { NodeId = idTok.Text, Line = tok.Line, Col = tok.Col };
            ParseSelectorSuffixes(sel);
            return Ended(sel);
        }
        if (Functions.Contains(name) && Peek.IsOp("("))
        {
            return ParseCall(tok);
        }
        if (name == "new" && (Peek.Type == TokenType.Ident || Peek.Type == TokenType.String))
        {
            // 'new Class { ... }' creates a node.
            Token classTok = Next();
            if (!allowNodeLiteral)
            {
                throw Error(tok, "a new node can't be created here");
            }
            if (!Peek.IsOp("{"))
            {
                throw Error(Peek, $"expected '{{' with the inputs after 'new {classTok.Text}' (eg 'new {classTok.Text} {{ input: value }}'), got {Peek.Describe()}");
            }
            return ParseNodeLiteral(tok, classTok.Text);
        }
        if (allowNodeLiteral && Peek.IsOp("{"))
        {
            throw BareLiteralError(tok, name);
        }
        if (Peek.IsOp("|") || Peek.IsOp("(") || Peek.IsOp("[") || (Peek.IsOp("?") && !Peek.SpaceBefore))
        {
            SelectorExpr sel = new() { Classes = [name], Line = tok.Line, Col = tok.Col };
            ParseSelectorSuffixes(sel);
            return Ended(sel);
        }
        return Ended(new NameExpr() { Name = name, Line = tok.Line, Col = tok.Col });
    }

    /// <summary>Records where an expression ends (the last token taken), if that's on the line it starts on.</summary>
    public T Ended<T>(T expr) where T : Expr
    {
        Token last = Index > 0 ? Tokens[Index - 1] : null;
        if (last is not null && last.EndLine == expr.Line)
        {
            expr.EndCol = last.EndCol;
        }
        return expr;
    }

    /// <summary>Parses alternatives, filters, index and optional marker after a selector's first class pattern.</summary>
    public void ParseSelectorSuffixes(SelectorExpr sel)
    {
        while (Peek.IsOp("|"))
        {
            if (sel.NodeId is not null)
            {
                throw Error(Peek, "'|' alternatives can't be combined with id(...)");
            }
            Next();
            if (Peek.IsOp("*"))
            {
                Next();
                sel.Classes.Add("*");
                continue;
            }
            sel.Classes.Add(ExpectName("a node class after '|'"));
        }
        while (Peek.IsOp("("))
        {
            Next();
            bool oldFilter = InFilter;
            InFilter = true;
            sel.Filters.Add(ParseExpr());
            while (Peek.IsOp(","))
            {
                Next();
                sel.Filters.Add(ParseExpr());
            }
            InFilter = oldFilter;
            ExpectOp(")", "to close the selector filter");
        }
        if (Peek.IsOp("["))
        {
            Next();
            if (Peek.IsIdent("first"))
            {
                Next();
                sel.Index = IndexKind.First;
            }
            else if (Peek.IsIdent("last"))
            {
                Next();
                sel.Index = IndexKind.Last;
            }
            else
            {
                bool oldFilter = InFilter;
                InFilter = false;
                sel.Index = IndexKind.Expr;
                sel.IndexExpr = ParseExpr();
                InFilter = oldFilter;
            }
            ExpectOp("]", "to close the selector index");
        }
        if (Peek.IsOp("?"))
        {
            Next();
            sel.Optional = true;
        }
    }

    /// <summary>Parses '{ input: value, ... }'.</summary>
    public List<FieldAssign> ParseFieldList()
    {
        ExpectOp("{", "to start the input list");
        bool oldFilter = InFilter;
        InFilter = false;
        List<FieldAssign> fields = [];
        HashSet<string> seen = [];
        while (!Peek.IsOp("}"))
        {
            Token nameTok = Peek;
            string fieldName = ExpectName("an input name");
            if (!seen.Add(fieldName))
            {
                throw Error(nameTok, $"input '{fieldName}' is given twice");
            }
            ExpectOp(":", $"after input name '{fieldName}'");
            Expr value = ParseExpr();
            fields.Add(new FieldAssign() { Name = fieldName, Value = value, Line = nameTok.Line });
            if (Peek.IsOp(","))
            {
                Next();
            }
        }
        ExpectOp("}", "to close the input list");
        InFilter = oldFilter;
        return fields;
    }

    /// <summary>The error for 'Class { ... }' without 'new' (or 'set'): the braces alone would be ambiguous.</summary>
    public static FlyPatchException BareLiteralError(Token classTok, string classText)
    {
        return Error(classTok, $"to create a node write 'new {classText} {{ ... }}'; to change existing ones, 'set {classText} {{ ... }}'");
    }

    /// <summary>Parses a node literal's inputs, after 'new Class'.</summary>
    public Expr ParseNodeLiteral(Token newTok, string className)
    {
        NodeLiteralExpr result = new() { ClassName = className, Line = newTok.Line, Col = newTok.Col };
        result.Fields = ParseFieldList();
        return result;
    }

    /// <summary>Parses a function call after its name.</summary>
    public Expr ParseCall(Token nameTok)
    {
        ExpectOp("(", "to start the argument list");
        bool oldFilter = InFilter;
        InFilter = false;
        CallExpr call = new() { Function = nameTok.Text, Line = nameTok.Line, Col = nameTok.Col };
        while (!Peek.IsOp(")"))
        {
            if (Peek.Type == TokenType.Ident && PeekNext.IsOp(":"))
            {
                string argName = Next().Text;
                Next();
                call.Named[argName] = ParseExpr();
            }
            else
            {
                if (call.Named.Count > 0)
                {
                    throw Error(Peek, "positional arguments must come before named arguments");
                }
                call.Args.Add(ParseExpr());
            }
            if (!Peek.IsOp(","))
            {
                break;
            }
            Next();
        }
        ExpectOp(")", "to close the argument list");
        InFilter = oldFilter;
        return call;
    }

    #endregion
}

/// <summary>Caches parsed scripts by their source text.</summary>
public static class ScriptCache
{
    /// <summary>Cached parse results: either a script or the parse error.</summary>
    public static ConcurrentDictionary<string, (Script, FlyPatchException)> Cache = new();

    /// <summary>Gets the parsed script for the given text, throwing a user error if it doesn't parse.</summary>
    /// <param name="text">The script text.</param>
    /// <param name="label">Which script it is, for error messages (see <see cref="FlyPatchException.Format"/>), or null for the FlyPatch Script parameter.</param>
    public static Script Get(string text, string label = null)
    {
        if (text.Length > Lexer.MaxLength)
        {
            // Not cached: the cache would hold on to the whole text.
            throw new SwarmUI.Utils.SwarmUserErrorException(Lexer.TooLongError().Format(null, label));
        }
        if (Cache.Count > 128)
        {
            Cache.Clear();
        }
        (Script script, FlyPatchException error) = Cache.GetOrAdd(text, t =>
        {
            try
            {
                return (Parser.ParseSource(t), null);
            }
            catch (FlyPatchException ex)
            {
                return (null, ex);
            }
        });
        if (error is not null)
        {
            throw new SwarmUI.Utils.SwarmUserErrorException(error.Format(text.Replace("\r\n", "\n").Split('\n'), label));
        }
        return script;
    }
}
