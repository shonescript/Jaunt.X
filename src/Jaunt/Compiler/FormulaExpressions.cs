using System;
using System.Collections.Generic;
using Acornima;
using Acornima.Ast;

namespace Jaunt.Compiler;

/// <summary>
/// On a failed JS parse, expose just the formula operands to Acornima as arguments of equal-width
/// placeholder calls. This keeps the original coordinates and the surrounding JS grammar (including
/// await, yield and private names). Only calls at the recorded spans receive a lowering in UserData.
/// </summary>
internal sealed class FormulaExpressions
{
    private enum Kind { If, Else, Switch, ForIn, ForOf }
    private readonly record struct Formula(Kind Kind, int End, List<int> Separators, int DefaultIndex = -1, bool Mutable = false);

    private readonly Dictionary<int, Formula> _formulas = new();
    public string Source { get; private set; } = "";
    public bool AllBound => _formulas.Count == 0;

    public static FormulaExpressions? TryRewrite(string source, bool isModule, JsCompileOptions? options = null, Action? checkpoint = null)
    {
        if (!source.Contains(';') || !(source.Contains("if", StringComparison.Ordinal) || source.Contains("else", StringComparison.Ordinal)
            || source.Contains("switch", StringComparison.Ordinal) || source.Contains("for", StringComparison.Ordinal))) return null;

        // Bound token buffering on a failed parse just as in TypeScriptEraser.
        options ??= JsCompileOptions.Default;
        long remaining = Math.Max(1024L, 16L * options.MaxNodes);
        var tokens = TypeScriptTokenReader.Read(source, isModule, _ =>
        {
            if (--remaining < 0)
                throw new JsCompileException("TooManyNodes", $"Source exceeds the AST node budget of {options.MaxNodes}.", options.SourceName, 0, 0);
        }, checkpoint: checkpoint);
        var close = new int[tokens.Count];
        var stack = new Stack<int>();
        var result = new FormulaExpressions();
        char[]? output = null;

        // Process closed groups inside out. Each header scan skips all nested groups, including templates.
        for (int i = 0; i < tokens.Count; i++)
        {
            if ((i & 1023) == 0) checkpoint?.Invoke();
            var token = tokens[i];
            if (token.Kind is TypeScriptTokenKind.TemplateStart or TypeScriptTokenKind.TemplateExpressionStart
                || token.Kind == TypeScriptTokenKind.Punctuator && token.Text(source) is "(" or "[" or "{")
                stack.Push(i);
            else if (token.Kind is TypeScriptTokenKind.TemplateEnd or TypeScriptTokenKind.TemplateExpressionEnd
                || token.Kind == TypeScriptTokenKind.Punctuator && token.Text(source) is ")" or "]" or "}")
            {
                if (!stack.TryPop(out int open)) return null;
                close[open] = i;
                if (open > 0 && tokens[open - 1].IsKeyword && tokens[open].Is(source, "(") && token.Is(source, ")"))
                    Header(open, i);
            }
        }
        if (output == null || stack.Count != 0) return null;
        result.Source = new string(output);
        return result;

        int Next(int i) => close[i] > i ? close[i] + 1 : i + 1;

        void Header(int open, int end)
        {
            var keyword = tokens[open - 1];
            var word = keyword.Text(source);
            if (word is not ("if" or "else" or "switch" or "for")) return;
            int first = open + 1, part = first, questions = 0, fallback = -1;
            List<int>? separators = null;
            for (int i = first; i < end; i = Next(i))
            {
                if ((i & 1023) == 0) checkpoint?.Invoke();
                if (tokens[i].Kind != TypeScriptTokenKind.Punctuator) continue;
                var text = tokens[i].Text(source);
                if (text is "," or "...") return;
                if (text is "?") { questions++; continue; }
                if (text is ":" && questions > 0) { questions--; continue; }
                if (text is not (";" or ":")) continue;
                int count = separators?.Count ?? 0;
                bool caseKey = word is "switch" && (count & 1) != 0;
                if (i == part || caseKey != (text is ":")) return;
                if (caseKey && i == part + 1 && tokens[part].Is(source, "_"))
                {
                    if (fallback >= 0) return;
                    fallback = count;
                }
                (separators ??= new()).Add(tokens[i].Start);
                part = i + 1;
            }
            if (separators == null || part == end) return;
            int limit = tokens[end].End;
            Formula formula;
            switch (word)
            {
                case "if" when separators.Count <= 2: formula = new(Kind.If, limit, separators); break;
                case "else" when separators.Count == 1: formula = new(Kind.Else, limit, separators); break;
                case "switch" when separators.Count % 2 == 0: formula = new(Kind.Switch, limit, separators, fallback); break;
                case "for" when separators.Count == 1:
                    int semi = part - 1;
                    bool mutable = tokens[first].Is(source, "let");
                    int binding = mutable || tokens[first].Is(source, "const") ? first + 1 : first;
                    if (binding >= semi) return;
                    int op = Next(binding);
                    if (op + 1 >= semi || tokens[op].Text(source) is not ("in" or "of")) return;
                    if (tokens[binding].Kind != TypeScriptTokenKind.Identifier && tokens[binding].Text(source) is not ("[" or "{")) return;
                    formula = new(tokens[op].Is(source, "in") ? Kind.ForIn : Kind.ForOf, limit, separators, Mutable: mutable);
                    // Parse the binding as the LHS of an assignment so Acornima also handles destructuring.
                    output ??= source.ToCharArray();
                    if (binding != first) output.AsSpan(tokens[first].Start, tokens[first].End - tokens[first].Start).Fill(' ');
                    output[tokens[op].Start] = '=';
                    output[tokens[op].Start + 1] = ' ';
                    break;
                default: return;
            }
            output ??= source.ToCharArray();
            output.AsSpan(keyword.Start, keyword.End - keyword.Start).Fill('$');
            foreach (int offset in separators) output[offset] = ',';
            result._formulas.Add(keyword.Start, formula);
        }
    }

    public void Bind(CallExpression call)
    {
        if (call.Callee is not Identifier || !_formulas.TryGetValue(call.Start, out var f) || call.End != f.End) return;
        _formulas.Remove(call.Start);
        ref readonly var args = ref call.Arguments;
        // Reject lexical disagreements (e.g. a slash interpreted as division instead of a regexp).
        if (args.Count != f.Separators.Count + 1)
            throw new CompileError("SyntaxError", "Invalid formula arguments.", call);
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] is SpreadElement || i > 0 && args[i].Start <= f.Separators[i - 1]
                || i < f.Separators.Count && args[i].End > f.Separators[i])
                throw new CompileError("SyntaxError", "Invalid formula operand.", args[i]);
        }
        switch (f.Kind)
        {
            case Kind.If:
            case Kind.Else:
                var otherwise = args.Count == 3 ? args[2] : new NonUpdateUnaryExpression(Operator.Void, new NumericLiteral(0, "0"));
                call.UserData = new ConditionalExpression(args[0], f.Kind == Kind.If ? args[1] : otherwise,
                    f.Kind == Kind.If ? otherwise : args[1])
                    { Range = call.Range, Location = call.Location };
                break;
            case Kind.Switch:
                var cases = new SwitchCase[args.Count / 2];
                for (int i = 1; i < args.Count; i += 2)
                {
                    var body = new NonSpecialExpressionStatement(args[i + 1]);
                    cases[i / 2] = new SwitchCase(i == f.DefaultIndex ? null : args[i], NodeList.Create<Statement>([body]));
                }
                call.UserData = new SwitchStatement(args[0], NodeList.Create(cases)) { Range = call.Range, Location = call.Location };
                break;
            default:
                if (args[0] is not AssignmentExpression { Operator: Operator.Assignment } head
                    || head.Left is not (Identifier or DestructuringPattern))
                    throw new CompileError("SyntaxError", "Expected a loop binding.", call);
                foreach (var id in ScopeAnalyzer.PatternIdentifiers(head.Left))
                    if (id.Name == "let") throw new CompileError("SyntaxError", "Invalid lexical binding 'let'.", id);
                var declaration = new VariableDeclaration(f.Mutable ? VariableDeclarationKind.Let : VariableDeclarationKind.Const,
                    NodeList.Create([new VariableDeclarator(head.Left, null)]));
                var projection = new NonSpecialExpressionStatement(args[1]);
                call.UserData = f.Kind == Kind.ForIn
                    ? new ForInStatement(declaration, head.Right, projection) { Range = call.Range, Location = call.Location }
                    : new ForOfStatement(declaration, head.Right, projection, false) { Range = call.Range, Location = call.Location };
                break;
        }
    }
}
