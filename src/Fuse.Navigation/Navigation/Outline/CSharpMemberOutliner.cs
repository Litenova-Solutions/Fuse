using Fuse.Navigation.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Navigation.Outline;

/// <summary>Outlines the members declared in a type body: methods, properties, fields, events, operators, enum members, and delegates, with bodies stripped.</summary>
internal sealed class CSharpMemberOutliner
{
    /// <summary>Creates a member outliner. Outlining holds no state, so one value serves every type.</summary>
    public CSharpMemberOutliner()
    {
    }

    /// <summary>The outline of one delegate declaration; doc summary and attributes are omitted in types-only mode.</summary>
    internal static OutlinedDeclarationResult OutlineDelegate(DelegateDeclarationSyntax declaration, SyntaxTree tree, bool typesOnly) =>
        new(
            "delegate",
            OutlineSignatureText.Signature(OutlineSignatureText.Flat(declaration.Modifiers), "delegate", OutlineSignatureText.SingleLine(declaration.ReturnType.ToString()), declaration.Identifier.Text, declaration.TypeParameterList, declaration.ParameterList, null, declaration.ConstraintClauses),
            OutlineSignatureText.LineOf(tree, declaration),
            typesOnly ? null : DeclarationDocCommentReader.DocSummaryOf(declaration),
            typesOnly ? [] : DeclarationDocCommentReader.AttributesOf(declaration),
            []);

    /// <summary>Adds the outline of one member; nested types are outlined by the type outliner, and anything without a signature is skipped.</summary>
    internal static void AddMember(MemberDeclarationSyntax member, SyntaxTree tree, List<OutlinedDeclarationResult> into)
    {
        switch (member)
        {
            case DelegateDeclarationSyntax delegateDeclaration:
                into.Add(OutlineDelegate(delegateDeclaration, tree, typesOnly: false));
                break;
            case MethodDeclarationSyntax method:
                into.Add(new OutlinedDeclarationResult(
                    "method",
                    OutlineSignatureText.Signature(OutlineSignatureText.Flat(method.Modifiers), "", OutlineSignatureText.SingleLine(method.ReturnType.ToString()), OutlineSignatureText.Explicit(method.ExplicitInterfaceSpecifier) + method.Identifier.Text, method.TypeParameterList, method.ParameterList, null, method.ConstraintClauses),
                    OutlineSignatureText.LineOf(tree, method),
                    DeclarationDocCommentReader.DocSummaryOf(method),
                    DeclarationDocCommentReader.AttributesOf(method),
                    []));
                break;
            case ConstructorDeclarationSyntax constructor:
                into.Add(new OutlinedDeclarationResult(
                    "constructor",
                    OutlineSignatureText.Signature(OutlineSignatureText.Flat(constructor.Modifiers), "", "", constructor.Identifier.Text, null, constructor.ParameterList, null, []),
                    OutlineSignatureText.LineOf(tree, constructor),
                    DeclarationDocCommentReader.DocSummaryOf(constructor),
                    DeclarationDocCommentReader.AttributesOf(constructor),
                    []));
                break;
            case PropertyDeclarationSyntax property:
                into.Add(new OutlinedDeclarationResult(
                    "property",
                    OutlineSignatureText.Signature(OutlineSignatureText.Flat(property.Modifiers), "", OutlineSignatureText.SingleLine(property.Type.ToString()), OutlineSignatureText.Explicit(property.ExplicitInterfaceSpecifier) + property.Identifier.Text, null, null, null, []) + " " + OutlineSignatureText.AccessorShape(property.AccessorList),
                    OutlineSignatureText.LineOf(tree, property),
                    DeclarationDocCommentReader.DocSummaryOf(property),
                    DeclarationDocCommentReader.AttributesOf(property),
                    []));
                break;
            case IndexerDeclarationSyntax indexer:
                into.Add(new OutlinedDeclarationResult(
                    "indexer",
                    OutlineSignatureText.Signature(OutlineSignatureText.Flat(indexer.Modifiers), "", OutlineSignatureText.SingleLine(indexer.Type.ToString()), "this", null, indexer.ParameterList, null, []) + " " + OutlineSignatureText.AccessorShape(indexer.AccessorList),
                    OutlineSignatureText.LineOf(tree, indexer),
                    DeclarationDocCommentReader.DocSummaryOf(indexer),
                    DeclarationDocCommentReader.AttributesOf(indexer),
                    []));
                break;
            case EventDeclarationSyntax evt:
                into.Add(new OutlinedDeclarationResult(
                    "event",
                    OutlineSignatureText.Signature(OutlineSignatureText.Flat(evt.Modifiers), "event", OutlineSignatureText.SingleLine(evt.Type.ToString()), OutlineSignatureText.Explicit(evt.ExplicitInterfaceSpecifier) + evt.Identifier.Text, null, null, null, []) + (evt.AccessorList is null ? "" : " " + OutlineSignatureText.AccessorShape(evt.AccessorList)),
                    OutlineSignatureText.LineOf(tree, evt),
                    DeclarationDocCommentReader.DocSummaryOf(evt),
                    DeclarationDocCommentReader.AttributesOf(evt),
                    []));
                break;
            case EventFieldDeclarationSyntax eventField:
                foreach (var variable in eventField.Declaration.Variables)
                {
                    into.Add(new OutlinedDeclarationResult(
                        "event",
                        OutlineSignatureText.Signature(OutlineSignatureText.Flat(eventField.Modifiers), "event", OutlineSignatureText.SingleLine(eventField.Declaration.Type.ToString()), variable.Identifier.Text, null, null, null, []),
                        OutlineSignatureText.LineOf(tree, variable),
                        DeclarationDocCommentReader.DocSummaryOf(eventField),
                        DeclarationDocCommentReader.AttributesOf(eventField),
                        []));
                }

                break;
            case FieldDeclarationSyntax field:
                AddField(field, tree, into);
                break;
            case OperatorDeclarationSyntax op:
                into.Add(new OutlinedDeclarationResult(
                    "operator",
                    OutlineSignatureText.Signature(OutlineSignatureText.Flat(op.Modifiers), "", OutlineSignatureText.SingleLine(op.ReturnType.ToString()) + " operator", OutlineSignatureText.Checked(op.CheckedKeyword) + op.OperatorToken.Text, null, op.ParameterList, null, []),
                    OutlineSignatureText.LineOf(tree, op),
                    DeclarationDocCommentReader.DocSummaryOf(op),
                    DeclarationDocCommentReader.AttributesOf(op),
                    []));
                break;
            case ConversionOperatorDeclarationSyntax conversion:
                into.Add(new OutlinedDeclarationResult(
                    "operator",
                    OutlineSignatureText.Signature(OutlineSignatureText.Flat(conversion.Modifiers), "operator", (conversion.ImplicitOrExplicitKeyword.Text + " " + OutlineSignatureText.Checked(conversion.CheckedKeyword)).Trim(), OutlineSignatureText.SingleLine(conversion.Type.ToString()), null, conversion.ParameterList, null, []),
                    OutlineSignatureText.LineOf(tree, conversion),
                    DeclarationDocCommentReader.DocSummaryOf(conversion),
                    DeclarationDocCommentReader.AttributesOf(conversion),
                    []));
                break;
            case EnumMemberDeclarationSyntax enumMember:
                into.Add(new OutlinedDeclarationResult(
                    "enummember",
                    enumMember.Identifier.Text + (enumMember.EqualsValue is null ? "" : " " + OutlineSignatureText.SingleLine(enumMember.EqualsValue.ToString())),
                    OutlineSignatureText.LineOf(tree, enumMember),
                    DeclarationDocCommentReader.DocSummaryOf(enumMember),
                    DeclarationDocCommentReader.AttributesOf(enumMember),
                    []));
                break;
            default:
                break;
        }
    }

    /// <summary>Adds one outline per variable of a field: constants always, other fields unless private and undocumented.</summary>
    private static void AddField(FieldDeclarationSyntax field, SyntaxTree tree, List<OutlinedDeclarationResult> into)
    {
        var isConst = field.Modifiers.Any(SyntaxKind.ConstKeyword);
        var isPrivate = field.Modifiers.Any(SyntaxKind.PrivateKeyword);
        if (!isConst && isPrivate && field.AttributeLists.Count == 0 && DeclarationDocCommentReader.DocSummaryOf(field) is null)
            return;
        foreach (var variable in field.Declaration.Variables)
        {
            into.Add(new OutlinedDeclarationResult(
                isConst ? "const" : "field",
                OutlineSignatureText.Signature(OutlineSignatureText.Flat(field.Modifiers), "", OutlineSignatureText.SingleLine(field.Declaration.Type.ToString()), variable.Identifier.Text, null, null, null, []) + (isConst && variable.Initializer is not null ? " " + OutlineSignatureText.SingleLine(variable.Initializer.ToString()) : ""),
                OutlineSignatureText.LineOf(tree, variable),
                DeclarationDocCommentReader.DocSummaryOf(field),
                DeclarationDocCommentReader.AttributesOf(field),
                []));
        }
    }
}
