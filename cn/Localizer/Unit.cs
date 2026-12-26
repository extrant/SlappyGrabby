using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>一段文本：一个字符串字面量、内插字符串，或用 + 拼起来的一整串（合成一句，占位符按顺序编号 {0} {1} …）。</summary>
sealed class Unit {
    public required ExpressionSyntax Node;      // 源码里被整体替换的节点
    public required string Text;                // 占位符写成 {0} 的原文；字面的花括号写成 {{ }}
    public required List<Hole> Holes;
    public required string Member;              // 所在成员
    public required string Class;               // 所在类
    public required string Use;                 // 用在哪（调用名 / 比较 / 赋值 …）
    public bool Utf8;
    public int Arg = -1;                        // 是调用的第几个参数（从 0 数）
    public bool Label;                          // ImGui 控件的标签（第一个参数），没有自带 ## ID
    public int Line;
}

/// <summary>占位符：表达式和它自己的对齐 / 格式。</summary>
sealed record Hole(ExpressionSyntax Expr, string Suffix);

static class Units {
    static bool IsText(ExpressionSyntax e) => e is InterpolatedStringExpressionSyntax
        || e is LiteralExpressionSyntax l && (l.IsKind(SyntaxKind.StringLiteralExpression) || l.IsKind(SyntaxKind.Utf8StringLiteralExpression));
    static ExpressionSyntax Bare(ExpressionSyntax e) { while(e is ParenthesizedExpressionSyntax p) e = p.Expression; return e; }
    static bool IsAdd(SyntaxNode? n) => n is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.AddExpression);

    public static IEnumerable<Unit> In(SyntaxNode root) {
        foreach(var node in root.DescendantNodes().OfType<ExpressionSyntax>()) {
            if(IsAdd(node) && !IsAdd(node.Parent) && Chain((BinaryExpressionSyntax)node) is { } joined) yield return Make(node, joined);
            else if(IsText(node) && !InChain(node)) yield return Make(node, new() { node });
        }
    }

    /// <summary>这一个节点自己的那段（套用译文时，里面的表达式已换过一轮）。</summary>
    public static Unit Of(ExpressionSyntax node) => Make(node, IsAdd(node) ? Chain((BinaryExpressionSyntax)node)! : new() { node });

    // a + b + c：第一段文字之前的若合起来是一个占位符（1 + 2 + "x" 是 3x）
    static List<ExpressionSyntax>? Chain(BinaryExpressionSyntax top) {
        var parts = new List<ExpressionSyntax>();
        ExpressionSyntax at = top;
        while(IsAdd(at)) { var b = (BinaryExpressionSyntax)at; parts.Insert(0, b.Right); at = b.Left; }
        parts.Insert(0, at);
        var first = parts.FindIndex(IsText);
        if(first < 0) return null;
        if(first > 1) {
            ExpressionSyntax left = top;
            for(var i = parts.Count - 1; i >= first; i--) left = ((BinaryExpressionSyntax)left).Left;
            parts.RemoveRange(0, first);
            parts.Insert(0, left);
        }
        return parts;
    }

    static bool InChain(ExpressionSyntax node) {
        SyntaxNode n = node;
        while(IsAdd(n.Parent)) n = n.Parent!;
        return n != node;
    }

    static Unit Make(ExpressionSyntax node, List<ExpressionSyntax> parts) {
        var text = new StringBuilder();
        var holes = new List<Hole>();
        var utf8 = false;
        foreach(var part in parts) {
            if(part is LiteralExpressionSyntax l && IsText(l)) {
                utf8 |= l.IsKind(SyntaxKind.Utf8StringLiteralExpression);
                text.Append(Escape(l.Token.ValueText));
            } else if(part is InterpolatedStringExpressionSyntax s) {
                foreach(var c in s.Contents) {
                    if(c is InterpolatedStringTextSyntax t) text.Append(Escape(TextOf(t, s)));
                    else if(c is InterpolationSyntax i) {
                        text.Append('{').Append(holes.Count).Append('}');
                        holes.Add(new(i.Expression, (i.AlignmentClause?.ToString() ?? "") + (i.FormatClause?.ToString() ?? "")));
                    }
                }
            } else {
                text.Append('{').Append(holes.Count).Append('}');
                holes.Add(new(part, ""));
            }
        }
        return new Unit {
            Node = node, Text = text.ToString(), Holes = holes, Utf8 = utf8, Arg = ArgOf(node), Label = holes.Count == 0 && !text.ToString().Contains("##") && IsLabel(node), Member = MemberOf(node), Class = node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "", Use = UseOf(node),
            Line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
        };
    }

    // 内插字符串里的文字：ValueText 已去掉转义，{{ }} 也已还原（原样字符串 $""" 里没有转义）
    static string TextOf(InterpolatedStringTextSyntax t, InterpolatedStringExpressionSyntax _) {
        var v = t.TextToken.ValueText;
        return v.Replace("{{", "{").Replace("}}", "}");
    }
    static string Escape(string s) => s.Replace("{", "{{").Replace("}", "}}");

    static string MemberOf(SyntaxNode n) {
        for(var p = n.Parent; p != null; p = p.Parent) switch(p) {
            case MethodDeclarationSyntax m: return m.Identifier.Text;
            case LocalFunctionStatementSyntax f: return f.Identifier.Text;
            case ConstructorDeclarationSyntax c: return c.Identifier.Text + ".ctor";
            case PropertyDeclarationSyntax pr: return pr.Identifier.Text;
            case FieldDeclarationSyntax fd: return fd.Declaration.Variables[0].Identifier.Text;
            case TypeDeclarationSyntax ty: return ty.Identifier.Text;
        }
        return "";
    }

    static int ArgOf(SyntaxNode n) => n.Parent is ArgumentSyntax { NameColon: null, Parent: ArgumentListSyntax list } a ? list.Arguments.IndexOf(a) : -1;

    static bool IsLabel(SyntaxNode n) => n.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax i } list } a && list.Arguments[0] == a
        && System.Text.RegularExpressions.Regex.IsMatch(i.Expression.ToString(), @"^ImGui\.(Button|SmallButton|Checkbox|RadioButton|Slider\w+|Drag(Float|Int)\w*|Combo|BeginCombo|BeginTabItem|Selectable|CollapsingHeader|Color(Edit|Picker)\d|Input(Text|Float|Int)\w*|BeginMenu|MenuItem|TreeNode)$");

    static string UseOf(SyntaxNode n) {
        for(var p = n.Parent; p != null; n = p, p = p.Parent) switch(p) {
            case AttributeSyntax a: return "attribute:" + a.Name;
            case ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax i }: return "call:" + i.Expression.ToString().Split('\n')[0].Trim();
            case ArgumentSyntax { Parent.Parent: ObjectCreationExpressionSyntax o }: return "new:" + o.Type;
            case ArgumentSyntax { Parent.Parent: ImplicitObjectCreationExpressionSyntax }: return "new:";
            case ArgumentSyntax { Parent.Parent: ElementAccessExpressionSyntax }: return "index";
            case ArgumentSyntax { Parent: TupleExpressionSyntax }: return "tuple";
            case ArgumentSyntax { Parent.Parent: ConstructorInitializerSyntax }: return "new:base";
            case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.EqualsExpression) || b.IsKind(SyntaxKind.NotEqualsExpression): return "compare";
            case ConstantPatternSyntax or CaseSwitchLabelSyntax: return "compare";
            case AssignmentExpressionSyntax s when s.Right == n: return "set:" + s.Left;
            case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax v }: return "set:" + v.Identifier.Text;
            case EqualsValueClauseSyntax { Parent: ParameterSyntax v }: return "default:" + v.Identifier.Text;
            case InterpolationSyntax: return "hole";
            case ReturnStatementSyntax or ArrowExpressionClauseSyntax: return "return";
            case SwitchExpressionArmSyntax: return "switch";
            case ThrowStatementSyntax or ThrowExpressionSyntax: return "throw";
            case StatementSyntax or MemberDeclarationSyntax: return "";
        }
        return "";
    }
}
