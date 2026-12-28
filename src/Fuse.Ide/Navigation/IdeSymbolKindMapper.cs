using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Ide.Navigation;

/// <summary>Maps Roslyn symbols and syntax declarations to LSP 3.17 <c>SymbolKind</c> integers.</summary>
internal sealed class IdeSymbolKindMapper
{
    internal const int NamespaceKind = 3;
    internal const int ClassKind = 5;
    internal const int MethodKind = 6;
    internal const int PropertyKind = 7;
    internal const int FieldKind = 8;
    internal const int ConstructorKind = 9;
    internal const int EnumKind = 10;
    internal const int InterfaceKind = 11;
    internal const int FunctionKind = 12;
    internal const int VariableKind = 13;
    internal const int ConstantKind = 14;
    internal const int EnumMemberKind = 22;
    internal const int StructKind = 23;
    internal const int EventKind = 24;
    internal const int OperatorKind = 25;

    internal int FromSymbol(ISymbol symbol) => symbol switch
    {
        INamespaceSymbol => NamespaceKind,
        INamedTypeSymbol { TypeKind: TypeKind.Interface } => InterfaceKind,
        INamedTypeSymbol { TypeKind: TypeKind.Struct } => StructKind,
        INamedTypeSymbol { TypeKind: TypeKind.Enum } => EnumKind,
        INamedTypeSymbol => ClassKind,
        IMethodSymbol { MethodKind: Microsoft.CodeAnalysis.MethodKind.Constructor or Microsoft.CodeAnalysis.MethodKind.StaticConstructor } => ConstructorKind,
        IMethodSymbol { MethodKind: Microsoft.CodeAnalysis.MethodKind.UserDefinedOperator or Microsoft.CodeAnalysis.MethodKind.Conversion } => OperatorKind,
        IMethodSymbol => MethodKind,
        IPropertySymbol => PropertyKind,
        IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } => EnumMemberKind,
        IFieldSymbol { IsConst: true } => ConstantKind,
        IFieldSymbol => FieldKind,
        IEventSymbol => EventKind,
        _ => VariableKind,
    };

    internal int FromDeclaration(MemberDeclarationSyntax member) => member switch
    {
        BaseNamespaceDeclarationSyntax => NamespaceKind,
        InterfaceDeclarationSyntax => InterfaceKind,
        StructDeclarationSyntax => StructKind,
        RecordDeclarationSyntax record when record.ClassOrStructKeyword.Text == "struct" => StructKind,
        EnumDeclarationSyntax => EnumKind,
        ClassDeclarationSyntax or RecordDeclarationSyntax or DelegateDeclarationSyntax => ClassKind,
        ConstructorDeclarationSyntax => ConstructorKind,
        OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax => OperatorKind,
        MethodDeclarationSyntax => MethodKind,
        PropertyDeclarationSyntax or IndexerDeclarationSyntax => PropertyKind,
        EventDeclarationSyntax or EventFieldDeclarationSyntax => EventKind,
        FieldDeclarationSyntax => FieldKind,
        _ => VariableKind,
    };
}
