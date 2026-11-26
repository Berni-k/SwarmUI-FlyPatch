using FlyPatch.Runtime;

namespace FlyPatch.Lang;

/// <summary>The points in Swarm's workflow generation where a patch block can run.</summary>
public enum HookKind
{
    Model, EveryModel, PreSample, PostSample, PreDecode, Image, FinalImage, Raw
}

/// <summary>A parsed FlyPatch script.</summary>
public class Script
{
    /// <summary>Top-level statements.</summary>
    public List<Stmt> Statements = [];

    /// <summary>Source lines, for error messages.</summary>
    public string[] SourceLines;
}

#region Expressions

/// <summary>Base class of all expressions.</summary>
public abstract class Expr
{
    /// <summary>1-based source line.</summary>
    public int Line;

    /// <summary>1-based source column.</summary>
    public int Col;

    /// <summary>For selectors and names: the column just past the end (0 if unknown or on a later line). Used by the editor to show what a selector matched.</summary>
    public int EndCol;
}

/// <summary>A literal constant.</summary>
public class LiteralExpr : Expr
{
    /// <summary>The literal value.</summary>
    public FlyValue Value;
}

/// <summary>A list literal.</summary>
public class ListExpr : Expr
{
    /// <summary>The list items.</summary>
    public List<Expr> Items = [];
}

/// <summary>An object literal, '{ key: value, ... }' (a JSON object, eg a bounding box for a widget input).</summary>
public class ObjectExpr : Expr
{
    /// <summary>The entries, in order.</summary>
    public List<FieldAssign> Fields = [];
}

/// <summary>A bare identifier: a patch variable if one exists, otherwise a node class selector.</summary>
public class NameExpr : Expr
{
    /// <summary>The identifier.</summary>
    public string Name;
}

/// <summary>A built-in variable, '$name'.</summary>
public class BuiltinExpr : Expr
{
    /// <summary>Name without the '$'.</summary>
    public string Name;
}

/// <summary>A slot, '@name'.</summary>
public class SlotExpr : Expr
{
    /// <summary>Name without the '@'.</summary>
    public string Name;
}

/// <summary>Which item of a selector's ordered matches to pick.</summary>
public enum IndexKind
{
    None, First, Last, Expr
}

/// <summary>A node selector: class patterns plus optional filters, index and optional marker.</summary>
public class SelectorExpr : Expr
{
    /// <summary>Class patterns (exact names, globs with '*'/'?', or "*" for all). Empty if <see cref="NodeId"/> is used.</summary>
    public List<string> Classes = [];

    /// <summary>Exact node ID, from 'id(...)', or null.</summary>
    public string NodeId;

    /// <summary>Filters, all of which must pass.</summary>
    public List<Expr> Filters = [];

    /// <summary>Index kind.</summary>
    public IndexKind Index = IndexKind.None;

    /// <summary>Index expression, if <see cref="Index"/> is <see cref="IndexKind.Expr"/>.</summary>
    public Expr IndexExpr;

    /// <summary>If true, no matches is not an error.</summary>
    public bool Optional;

    /// <summary>Readable form, for error messages.</summary>
    public string Describe()
    {
        string result = NodeId is not null ? $"id({NodeId})" : string.Join("|", Classes);
        if (Filters.Count > 0)
        {
            result += "(...)";
        }
        if (Index == IndexKind.First)
        {
            result += "[first]";
        }
        else if (Index == IndexKind.Last)
        {
            result += "[last]";
        }
        else if (Index == IndexKind.Expr)
        {
            result += "[...]";
        }
        return result;
    }
}

/// <summary>A node literal, 'Class { input: value, ... }', which creates a node.</summary>
public class NodeLiteralExpr : Expr
{
    /// <summary>The node class_type.</summary>
    public string ClassName;

    /// <summary>The given inputs, in source order.</summary>
    public List<FieldAssign> Fields = [];
}

/// <summary>
/// 'branch value:' with a block, as the value of an assignment: the block's changes to the nodes the value is built from go into copies of
/// them, and the result is the copy of the value. The workflow itself stays as it was.
/// </summary>
public class BranchExpr : Expr
{
    /// <summary>The value to branch from.</summary>
    public Expr Source;

    /// <summary>The statements that change the branch.</summary>
    public List<Stmt> Body = [];
}

/// <summary>One 'input: value' pair.</summary>
public class FieldAssign
{
    /// <summary>Input name.</summary>
    public string Name;

    /// <summary>Value expression.</summary>
    public Expr Value;

    /// <summary>Source line.</summary>
    public int Line;
}

/// <summary>How a member access chooses between outputs and inputs.</summary>
public enum MemberMode
{
    Auto, Out, In
}

/// <summary>A member access, 'target.member'.</summary>
public class MemberExpr : Expr
{
    /// <summary>The object being accessed.</summary>
    public Expr Target;

    /// <summary>The member name (or index digits).</summary>
    public string Member;

    /// <summary>True if the member was written as a number.</summary>
    public bool IsIndex;

    /// <summary>Output/input disambiguation mode.</summary>
    public MemberMode Mode = MemberMode.Auto;
}

/// <summary>A built-in function call.</summary>
public class CallExpr : Expr
{
    /// <summary>Function name.</summary>
    public string Function;

    /// <summary>Positional arguments.</summary>
    public List<Expr> Args = [];

    /// <summary>Named arguments.</summary>
    public Dictionary<string, Expr> Named = [];
}

/// <summary>A unary operator.</summary>
public class UnaryExpr : Expr
{
    /// <summary>The operator ('-' or 'not').</summary>
    public string Op;

    /// <summary>The operand.</summary>
    public Expr Operand;
}

/// <summary>A binary operator.</summary>
public class BinaryExpr : Expr
{
    /// <summary>The operator.</summary>
    public string Op;

    /// <summary>Left operand.</summary>
    public Expr Left;

    /// <summary>Right operand.</summary>
    public Expr Right;
}

/// <summary>Filter-only: 'from SEL' (the node takes an input from SEL).</summary>
public class FromFilterExpr : Expr
{
    /// <summary>The source selector.</summary>
    public Expr Source;
}

/// <summary>Filter-only: 'to SEL' (the node feeds SEL).</summary>
public class ToFilterExpr : Expr
{
    /// <summary>The destination selector.</summary>
    public Expr Dest;
}

/// <summary>Filter-only: 'in X' (the node is X's node, or one X is built on at any depth: X's chain).</summary>
public class InFilterExpr : Expr
{
    /// <summary>What the chain belongs to (a slot, node, output or selector).</summary>
    public Expr Target;
}

/// <summary>Filter-only: 'has input' (the input is present).</summary>
public class HasFilterExpr : Expr
{
    /// <summary>The input name.</summary>
    public string Input;
}

/// <summary>Filter-only: 'new' (the node was created by this patch).</summary>
public class NewFilterExpr : Expr
{
}

#endregion

#region Statements

/// <summary>Base class of all statements.</summary>
public abstract class Stmt
{
    /// <summary>1-based source line.</summary>
    public int Line;
}

/// <summary>'on hook:' block.</summary>
public class OnStmt : Stmt
{
    /// <summary>Which hook.</summary>
    public HookKind Hook;

    /// <summary>Block body.</summary>
    public List<Stmt> Body = [];
}

/// <summary>'target.input = value' or 'set target { a: 1, b: 2 }' (a null value removes the input).</summary>
public class SetStmt : Stmt
{
    /// <summary>The node(s) to modify.</summary>
    public Expr Target;

    /// <summary>The inputs to set.</summary>
    public List<FieldAssign> Fields = [];
}

/// <summary>'reroute old -> new'.</summary>
public class RerouteStmt : Stmt
{
    /// <summary>The output whose consumers are moved.</summary>
    public Expr From;

    /// <summary>The output they move to.</summary>
    public Expr To;
}

/// <summary>Which side of the target a splice goes on.</summary>
public enum SpliceDirection
{
    After, Before, Auto
}

/// <summary>'splice [after|before] X:'.</summary>
public class SpliceStmt : Stmt
{
    /// <summary>After an output, before an input, or Auto (decided at run time from what the target is).</summary>
    public SpliceDirection Direction;

    /// <summary>For 'after': the output(s). For 'before': the node(s) whose input is targeted. For Auto: the whole target expression.</summary>
    public Expr Target;

    /// <summary>For 'before': the input name.</summary>
    public string Input;

    /// <summary>The chain lines.</summary>
    public List<Stmt> Body = [];
}

/// <summary>'remove SEL'.</summary>
public class RemoveStmt : Stmt
{
    /// <summary>Nodes to remove.</summary>
    public Expr Target;
}

/// <summary>'bypass SEL' or 'bypass SEL.input'.</summary>
public class BypassStmt : Stmt
{
    /// <summary>Nodes to bypass.</summary>
    public Expr Target;

    /// <summary>Explicit pass-through input, or null.</summary>
    public string Via;
}

/// <summary>'save value [as label]'.</summary>
public class SaveStmt : Stmt
{
    /// <summary>The image/latent to save.</summary>
    public Expr Value;

    /// <summary>Optional label.</summary>
    public Expr Label;
}

/// <summary>One 'if'/'elif' branch.</summary>
public class IfBranch
{
    /// <summary>Condition.</summary>
    public Expr Condition;

    /// <summary>Body.</summary>
    public List<Stmt> Body = [];
}

/// <summary>'if'/'elif'/'else'.</summary>
public class IfStmt : Stmt
{
    /// <summary>The 'if' and 'elif' branches, in order.</summary>
    public List<IfBranch> Branches = [];

    /// <summary>The 'else' body, or null.</summary>
    public List<Stmt> Else;
}

/// <summary>'for name in SEL:'.</summary>
public class ForStmt : Stmt
{
    /// <summary>Loop variable.</summary>
    public string Var;

    /// <summary>The selector to iterate.</summary>
    public Expr Source;

    /// <summary>Body.</summary>
    public List<Stmt> Body = [];
}

/// <summary>'require node "A", "B"', 'require model_class "a", "b"' or 'require expr, expr'.</summary>
public class RequireStmt : Stmt
{
    /// <summary>True for the 'require node' form.</summary>
    public bool Nodes;

    /// <summary>For 'require model_class "a", "b"': the model families or architectures the script is for (any one will do), or null for other forms.</summary>
    public List<string> ModelClasses;

    /// <summary>The required items.</summary>
    public List<Expr> Items = [];

    /// <summary>For 'require node ... from "url"': the git repository of the node pack that provides the nodes (a cleaned https URL), or null.</summary>
    public string Source;
}

/// <summary>'param name = default [between min and max | in [choices] | in Node.input]': a script setting, shown as a control under the FlyPatch Script parameter. Top level only.</summary>
public class ParamStmt : Stmt
{
    /// <summary>The variable name it sets.</summary>
    public string Name;

    /// <summary>The default value (a number, string or boolean literal).</summary>
    public FlyValue Default;

    /// <summary>For numbers: the allowed range, or null.</summary>
    public FlyValue Min, Max;

    /// <summary>The allowed values, or null for any value of the default's type.</summary>
    public List<FlyValue> Choices;

    /// <summary>
    /// For 'in Node.input': the node class and input whose dropdown list the control offers, or null. The list is only an offer, the value isn't
    /// checked against it: a file can be newer than Swarm's copy of the list.
    /// </summary>
    public string ChoicesClass, ChoicesInput;

    /// <summary>The label its control shows ('as "Label"'), or null to show a readable form of the name.</summary>
    public string Label;
}

/// <summary>'log expr'.</summary>
public class LogStmt : Stmt
{
    /// <summary>Message.</summary>
    public Expr Message;
}

/// <summary>'fail expr'.</summary>
public class FailStmt : Stmt
{
    /// <summary>Message.</summary>
    public Expr Message;
}

/// <summary>'name = expr'.</summary>
public class AssignStmt : Stmt
{
    /// <summary>Variable name.</summary>
    public string Name;

    /// <summary>Value.</summary>
    public Expr Value;
}

/// <summary>'@slot = expr'.</summary>
public class SlotAssignStmt : Stmt
{
    /// <summary>Slot name without '@'.</summary>
    public string Slot;

    /// <summary>Value.</summary>
    public Expr Value;
}

/// <summary>A bare expression used as a statement (e.g. creating a node without naming it).</summary>
public class ExprStmt : Stmt
{
    /// <summary>The expression.</summary>
    public Expr Value;
}

#endregion
