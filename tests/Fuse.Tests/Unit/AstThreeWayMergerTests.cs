using Fuse.Judge.Merge;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Tests.Unit;

public class AstThreeWayMergerTests
{
    private static SemanticMergeResult Merge(string baseText, string currentText, string incomingText) =>
        AstThreeWayMerger.TryMerge(baseText, currentText, incomingText, "Lib/File.cs");

    private static string MergedText(SemanticMergeResult result)
    {
        Assert.True(result.Merged, result.ConflictReason ?? "the merge conflicted");
        Assert.Null(result.ConflictReason);
        return result.Text!;
    }

    private static string ConflictText(SemanticMergeResult result)
    {
        Assert.False(result.Merged);
        Assert.Null(result.Text);
        Assert.NotNull(result.ConflictReason);
        return result.ConflictReason!;
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private static void AssertAppearsInOrder(string text, params string[] needles)
    {
        var index = -1;
        foreach (var needle in needles)
        {
            var found = text.IndexOf(needle, index + 1, StringComparison.Ordinal);
            Assert.True(found > index, $"expected '{needle}' after index {index}");
            index = found;
        }
    }

    private static List<string> UsingsOf(string text)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
        return root.DescendantNodes().OfType<UsingDirectiveSyntax>().Select(u => u.Name?.ToString() ?? string.Empty).ToList();
    }

    [Fact]
    public void Both_add_different_usings_merges_as_a_sorted_union()
    {
        const string Base = "using System;\n\npublic class C\n{\n    public int M() => 1;\n}\n";
        var current = Base.Replace("using System;\n", "using System;\nusing System.Text;\n", StringComparison.Ordinal);
        var incoming = Base.Replace("using System;\n", "using System;\nusing System.IO;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Equal(["System", "System.IO", "System.Text"], UsingsOf(text));
        Assert.Equal(1, CountOccurrences(text, "using System.Text;"));
        Assert.Equal(1, CountOccurrences(text, "using System.IO;"));
    }

    [Fact]
    public void Both_add_the_same_using_once()
    {
        const string Base = "using System;\n\npublic class C\n{\n}\n";
        var changed = Base.Replace("using System;\n", "using System;\nusing System.Text;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, changed, changed));

        Assert.Equal(["System", "System.Text"], UsingsOf(text));
        Assert.Equal(1, CountOccurrences(text, "using System.Text;"));
    }

    [Fact]
    public void Global_usings_sort_before_plain_usings()
    {
        const string Base = "using System;\n\npublic class C\n{\n}\n";
        var current = "global using System.Linq;\n" + Base;
        var incoming = Base.Replace("using System;\n", "using System;\nusing System.Text;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Equal(["System.Linq", "System", "System.Text"], UsingsOf(text));
        AssertAppearsInOrder(text, "global using System.Linq;", "using System;", "using System.Text;");
    }

    [Fact]
    public void Static_usings_sort_after_plain_usings_and_alias_usings_last_and_dedupe()
    {
        const string Base = "using System;\n\npublic class C\n{\n}\n";
        var current = Base.Replace("using System;\n", "using System;\nusing static System.Math;\n", StringComparison.Ordinal);
        var incoming = Base.Replace("using System;\n", "using System;\nusing static System.Math;\nusing IO = System.IO;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        AssertAppearsInOrder(text, "using System;", "using static System.Math;", "using IO = System.IO;");
        Assert.Equal(1, CountOccurrences(text, "using static System.Math;"));
    }

    [Fact]
    public void Both_replace_the_same_using_differently_conflicts_naming_it_and_its_line()
    {
        const string Base = "using Foo;\n\npublic class C\n{\n}\n";
        var current = Base.Replace("using Foo;", "using Bar;", StringComparison.Ordinal);
        var incoming = Base.Replace("using Foo;", "using Baz;", StringComparison.Ordinal);

        var reason = ConflictText(Merge(Base, current, incoming));

        Assert.Contains("using Foo;", reason, StringComparison.Ordinal);
        Assert.Contains("Lib/File.cs", reason, StringComparison.Ordinal);
        Assert.Contains("line 1", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Usings_inside_a_block_namespace_merge_sorted()
    {
        const string Base = "namespace N\n{\n    using System;\n\n    public class C\n    {\n    }\n}\n";
        var current = Base.Replace("    using System;\n", "    using System;\n    using System.Text;\n", StringComparison.Ordinal);
        var incoming = Base.Replace("    using System;\n", "    using System;\n    using System.IO;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Equal(["System", "System.IO", "System.Text"], UsingsOf(text));
    }

    [Fact]
    public void One_side_removes_a_using_and_the_other_adds_one_merge()
    {
        const string Base = "using System;\nusing Foo;\n\npublic class C\n{\n}\n";
        var current = Base.Replace("using Foo;\n", string.Empty, StringComparison.Ordinal);
        var incoming = Base.Replace("using Foo;\n", "using Foo;\nusing Bar;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Equal(["Bar", "System"], UsingsOf(text));
        Assert.DoesNotContain("using Foo;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_add_distinct_methods_to_the_same_class()
    {
        const string Base = "namespace Lib;\n\npublic class C\n{\n    public int M1() => 1;\n}\n";
        var current = Base.Replace("    public int M1() => 1;\n", "    public int M1() => 1;\n    public int M2() => 2;\n", StringComparison.Ordinal);
        var incoming = Base.Replace("    public int M1() => 1;\n", "    public int M1() => 1;\n    public int M3() => 3;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        AssertAppearsInOrder(text, "int M1()", "int M2()", "int M3()");
        Assert.Equal(1, CountOccurrences(text, "int M2()"));
        Assert.Equal(1, CountOccurrences(text, "int M3()"));
    }

    [Fact]
    public void Both_add_a_property_a_field_and_a_nested_type_to_the_same_class()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n}\n";
        var current = Base.Replace("    public int M1() => 1;\n", "    public int M1() => 1;\n    public int P { get; set; }\n", StringComparison.Ordinal);
        var incoming = Base.Replace("    public int M1() => 1;\n", "    public int M1() => 1;\n    public int F;\n\n    public class N\n    {\n    }\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("public int P { get; set; }", text, StringComparison.Ordinal);
        Assert.Contains("public int F;", text, StringComparison.Ordinal);
        Assert.Contains("public class N", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_add_the_same_method_once()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n}\n";
        var changed = Base.Replace("    public int M1() => 1;\n", "    public int M1() => 1;\n    public int M2() => 2;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, changed, changed));

        Assert.Equal(1, CountOccurrences(text, "int M2()"));
    }

    [Fact]
    public void Both_add_methods_to_the_same_struct()
    {
        const string Base = "public struct S\n{\n    public int X;\n}\n";
        var current = Base.Replace("    public int X;\n", "    public int X;\n    public int M2() => 2;\n", StringComparison.Ordinal);
        var incoming = Base.Replace("    public int X;\n", "    public int X;\n    public int M3() => 3;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("int M2()", text, StringComparison.Ordinal);
        Assert.Contains("int M3()", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_add_methods_to_the_same_record()
    {
        const string Base = "public record C(int X);\n";
        const string Current = "public record C(int X)\n{\n    public int M2() => 2;\n}\n";
        const string Incoming = "public record C(int X)\n{\n    public int M3() => 3;\n}\n";

        var text = MergedText(Merge(Base, Current, Incoming));

        Assert.Contains("record C(int X)", text, StringComparison.Ordinal);
        Assert.Contains("int M2()", text, StringComparison.Ordinal);
        Assert.Contains("int M3()", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_add_a_member_to_the_same_nested_type()
    {
        const string Base = "public class Outer\n{\n    public class Inner\n    {\n        public int M1() => 1;\n    }\n}\n";
        var current = Base.Replace("        public int M1() => 1;\n", "        public int M1() => 1;\n        public int M2() => 2;\n", StringComparison.Ordinal);
        var incoming = Base.Replace("        public int M1() => 1;\n", "        public int M1() => 1;\n        public int M3() => 3;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        AssertAppearsInOrder(text, "int M1()", "int M2()", "int M3()");
    }

    [Fact]
    public void Both_add_methods_to_the_same_interface()
    {
        const string Base = "public interface I\n{\n    void M1();\n}\n";
        var current = Base.Replace("    void M1();\n", "    void M1();\n    void M2();\n", StringComparison.Ordinal);
        var incoming = Base.Replace("    void M1();\n", "    void M1();\n    void M3();\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("void M2();", text, StringComparison.Ordinal);
        Assert.Contains("void M3();", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Disjoint_member_edits_in_the_same_class_merge()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n    public int M2() => 2;\n}\n";
        var current = Base.Replace("public int M1() => 1;", "public int M1() => 1 + 0;", StringComparison.Ordinal);
        var incoming = Base.Replace("public int M2() => 2;", "public int M2() => 2 + 0;", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("public int M1() => 1 + 0;", text, StringComparison.Ordinal);
        Assert.Contains("public int M2() => 2 + 0;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void One_side_edits_a_member_and_the_other_adds_one_merge()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n    public int M2() => 2;\n}\n";
        var current = Base.Replace("public int M1() => 1;", "public int M1() => 1 + 0;", StringComparison.Ordinal);
        var incoming = Base.Replace("    public int M2() => 2;\n", "    public int M2() => 2;\n    public int M3() => 3;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("public int M1() => 1 + 0;", text, StringComparison.Ordinal);
        Assert.Contains("public int M3() => 3;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Overloads_edited_on_each_side_merge()
    {
        const string Base = "public class C\n{\n    public int M(int a) => a;\n    public int M(string s) => s.Length;\n}\n";
        var current = Base.Replace("public int M(int a) => a;", "public int M(int a) => a + 0;", StringComparison.Ordinal);
        var incoming = Base.Replace("public int M(string s) => s.Length;", "public int M(string s) => s.Length + 0;", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("public int M(int a) => a + 0;", text, StringComparison.Ordinal);
        Assert.Contains("public int M(string s) => s.Length + 0;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_append_statements_to_the_same_method_in_candidate_order()
    {
        const string Base = "public class C\n{\n    public void Register()\n    {\n        services.AddCore();\n    }\n}\n";
        var current = Base.Replace("        services.AddCore();\n", "        services.AddCore();\n        services.AddLogging();\n", StringComparison.Ordinal);
        var incoming = Base.Replace("        services.AddCore();\n", "        services.AddCore();\n        services.AddHealthChecks();\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        AssertAppearsInOrder(text, "services.AddCore();", "services.AddLogging();", "services.AddHealthChecks();");
        Assert.Equal(1, CountOccurrences(text, "services.AddLogging();"));
        Assert.Equal(1, CountOccurrences(text, "services.AddHealthChecks();"));
    }

    [Fact]
    public void Both_append_the_same_statement_to_the_same_method_once()
    {
        const string Base = "public class C\n{\n    public void Register()\n    {\n        services.AddCore();\n    }\n}\n";
        var changed = Base.Replace("        services.AddCore();\n", "        services.AddCore();\n        services.AddLogging();\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, changed, changed));

        Assert.Equal(1, CountOccurrences(text, "services.AddLogging();"));
    }

    [Fact]
    public void One_side_appends_a_statement_and_the_other_edits_an_earlier_statement_merge()
    {
        const string Base = "public class C\n{\n    public void Register()\n    {\n        services.AddCore();\n    }\n}\n";
        var current = Base.Replace("services.AddCore();", "services.AddCore(1);", StringComparison.Ordinal);
        var incoming = Base.Replace("        services.AddCore();\n", "        services.AddCore();\n        services.AddLogging();\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        AssertAppearsInOrder(text, "services.AddCore(1);", "services.AddLogging();");
    }

    [Fact]
    public void Both_append_statements_to_different_methods_merge()
    {
        const string Base = "public class C\n{\n    public void First()\n    {\n        services.AddCore();\n    }\n\n    public void Second()\n    {\n        services.AddCore();\n    }\n}\n";
        var current = Base.Replace(
            "    public void First()\n    {\n        services.AddCore();\n    }\n",
            "    public void First()\n    {\n        services.AddCore();\n        services.AddLogging();\n    }\n",
            StringComparison.Ordinal);
        var incoming = Base.Replace(
            "    public void Second()\n    {\n        services.AddCore();\n    }\n",
            "    public void Second()\n    {\n        services.AddCore();\n        services.AddHealthChecks();\n    }\n",
            StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("services.AddLogging();", text, StringComparison.Ordinal);
        Assert.Contains("services.AddHealthChecks();", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_append_statements_inside_the_same_block_statement_merge()
    {
        const string Base = "public class C\n{\n    public void Register()\n    {\n        {\n            services.AddCore();\n        }\n    }\n}\n";
        var current = Base.Replace("            services.AddCore();\n", "            services.AddCore();\n            services.AddLogging();\n", StringComparison.Ordinal);
        var incoming = Base.Replace("            services.AddCore();\n", "            services.AddCore();\n            services.AddHealthChecks();\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        AssertAppearsInOrder(text, "services.AddCore();", "services.AddLogging();", "services.AddHealthChecks();");
    }

    [Fact]
    public void Both_append_statements_to_the_same_local_function_merge()
    {
        const string Base = "public class C\n{\n    public void Register()\n    {\n        void Local()\n        {\n            services.AddCore();\n        }\n    }\n}\n";
        var current = Base.Replace("            services.AddCore();\n", "            services.AddCore();\n            services.AddLogging();\n", StringComparison.Ordinal);
        var incoming = Base.Replace("            services.AddCore();\n", "            services.AddCore();\n            services.AddHealthChecks();\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        AssertAppearsInOrder(text, "services.AddCore();", "services.AddLogging();", "services.AddHealthChecks();");
    }

    [Fact]
    public void Both_append_statements_to_the_same_constructor_merge()
    {
        const string Base = "public class C\n{\n    public C()\n    {\n        services.AddCore();\n    }\n}\n";
        var current = Base.Replace("        services.AddCore();\n", "        services.AddCore();\n        services.AddLogging();\n", StringComparison.Ordinal);
        var incoming = Base.Replace("        services.AddCore();\n", "        services.AddCore();\n        services.AddHealthChecks();\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        AssertAppearsInOrder(text, "services.AddCore();", "services.AddLogging();", "services.AddHealthChecks();");
    }

    [Fact]
    public void Both_edit_the_same_statement_in_the_same_method_conflict_with_name_and_line()
    {
        const string Base = "public class C\n{\n    public int Add(int a, int b)\n    {\n        return a + b;\n    }\n}\n";
        var current = Base.Replace("return a + b;", "return a + b + 0;", StringComparison.Ordinal);
        var incoming = Base.Replace("return a + b;", "return a - b;", StringComparison.Ordinal);

        var reason = ConflictText(Merge(Base, current, incoming));

        Assert.Contains("'Add'", reason, StringComparison.Ordinal);
        Assert.Contains("Lib/File.cs", reason, StringComparison.Ordinal);
        Assert.Contains("line 5", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_change_the_same_method_signature_differently_conflict_with_name_and_lines()
    {
        const string Base = "public class C\n{\n    public int Add(int a, int b)\n    {\n        return a + b;\n    }\n}\n";
        var current = Base.Replace("public int Add(int a, int b)", "public int Add(long a, int b)", StringComparison.Ordinal);
        var incoming = Base.Replace("public int Add(int a, int b)", "public long Add(int a, int b)", StringComparison.Ordinal);

        var reason = ConflictText(Merge(Base, current, incoming));

        Assert.Contains("'Add'", reason, StringComparison.Ordinal);
        Assert.Contains("lines 3-6", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void One_side_changes_a_signature_and_the_other_appends_a_statement_merge()
    {
        const string Base = "public class C\n{\n    public int Add(int a, int b)\n    {\n        var total = a + b;\n        return total;\n    }\n}\n";
        var current = Base.Replace("public int Add(int a, int b)", "public long Add(int a, int b)", StringComparison.Ordinal);
        var incoming = Base.Replace("        return total;\n", "        services.AddLogging();\n        return total;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("public long Add(int a, int b)", text, StringComparison.Ordinal);
        AssertAppearsInOrder(text, "var total = a + b;", "services.AddLogging();", "return total;");
    }

    [Fact]
    public void Both_edit_the_same_expression_bodied_method_differently_conflict()
    {
        const string Base = "public class C\n{\n    public int M() => 1;\n}\n";
        var current = Base.Replace("public int M() => 1;", "public int M() => 2;", StringComparison.Ordinal);
        var incoming = Base.Replace("public int M() => 1;", "public int M() => 3;", StringComparison.Ordinal);

        var reason = ConflictText(Merge(Base, current, incoming));

        Assert.Contains("'M'", reason, StringComparison.Ordinal);
        Assert.Contains("line 3", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Delete_versus_edit_of_the_same_member_conflicts()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n    public int M2() => 2;\n}\n";
        var current = Base.Replace("    public int M2() => 2;\n", string.Empty, StringComparison.Ordinal);
        var incoming = Base.Replace("public int M2() => 2;", "public int M2() => 2 + 0;", StringComparison.Ordinal);

        var reason = ConflictText(Merge(Base, current, incoming));

        Assert.Contains("'M2'", reason, StringComparison.Ordinal);
        Assert.Contains("line 4", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_delete_the_same_member_merge()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n    public int M2() => 2;\n}\n";
        var changed = Base.Replace("    public int M2() => 2;\n", string.Empty, StringComparison.Ordinal);

        var text = MergedText(Merge(Base, changed, changed));

        Assert.Contains("public int M1() => 1;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("M2", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Delete_and_edit_disjoint_members_merge_when_an_unchanged_member_separates_them()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n    public int M2() => 2;\n    public int M3() => 3;\n    public int M4() => 4;\n}\n";
        var current = Base.Replace("    public int M2() => 2;\n", string.Empty, StringComparison.Ordinal);
        var incoming = Base.Replace("public int M4() => 4;", "public int M4() => 4 + 0;", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.DoesNotContain("M2", text, StringComparison.Ordinal);
        Assert.Contains("public int M4() => 4 + 0;", text, StringComparison.Ordinal);
        Assert.Contains("public int M3() => 3;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_change_a_class_header_differently_conflict()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n}\n";
        var current = Base.Replace("public class C\n", "public class C : System.IDisposable\n", StringComparison.Ordinal);
        var incoming = Base.Replace("public class C\n", "public class C : System.ICloneable\n", StringComparison.Ordinal);

        var reason = ConflictText(Merge(Base, current, incoming));

        Assert.Contains("'C'", reason, StringComparison.Ordinal);
        Assert.Contains("lines 1-4", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void One_side_changes_a_class_header_and_the_other_adds_a_member_merge()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n}\n";
        var current = Base.Replace("public class C\n", "public class C : System.IDisposable\n", StringComparison.Ordinal);
        var incoming = Base.Replace("    public int M1() => 1;\n", "    public int M1() => 1;\n    public int M2() => 2;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("public class C : System.IDisposable", text, StringComparison.Ordinal);
        Assert.Contains("public int M2() => 2;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_add_types_to_the_same_block_namespace_merge()
    {
        const string Base = "namespace N\n{\n    public class A\n    {\n    }\n}\n";
        var current = Base.Replace("    public class A\n    {\n    }\n", "    public class A\n    {\n    }\n\n    public class B\n    {\n    }\n", StringComparison.Ordinal);
        var incoming = Base.Replace("    public class A\n    {\n    }\n", "    public class A\n    {\n    }\n\n    public class C\n    {\n    }\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        AssertAppearsInOrder(text, "public class A", "public class B", "public class C");
    }

    [Fact]
    public void Additions_to_different_types_in_the_same_file_merge()
    {
        const string Base = "public class A\n{\n    public int M1() => 1;\n}\n\npublic class B\n{\n    public int M1() => 1;\n}\n";
        var current = Base.Replace(
            "public class A\n{\n    public int M1() => 1;\n}\n",
            "public class A\n{\n    public int M1() => 1;\n    public int M2() => 2;\n}\n",
            StringComparison.Ordinal);
        var incoming = Base.Replace(
            "public class B\n{\n    public int M1() => 1;\n}\n",
            "public class B\n{\n    public int M1() => 1;\n    public int M2() => 2;\n}\n",
            StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Equal(2, CountOccurrences(text, "public int M2() => 2;"));
    }

    [Fact]
    public void Both_append_top_level_statements_in_candidate_order()
    {
        const string Base = "Console.WriteLine(1);\n";
        var current = Base + "Console.WriteLine(2);\n";
        var incoming = Base + "Console.WriteLine(3);\n";

        var text = MergedText(Merge(Base, current, incoming));

        AssertAppearsInOrder(text, "Console.WriteLine(1);", "Console.WriteLine(2);", "Console.WriteLine(3);");
    }

    [Fact]
    public void Accessor_additions_on_both_sides_merge()
    {
        const string Base = "public class C\n{\n    public int X { get; }\n}\n";
        var current = Base.Replace("public int X { get; }", "public int X { get; set; }", StringComparison.Ordinal);
        var incoming = Base.Replace("public int X { get; }", "public int X { get; init; }", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("get;", text, StringComparison.Ordinal);
        Assert.Contains("set;", text, StringComparison.Ordinal);
        Assert.Contains("init;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_edit_the_same_accessor_body_differently_conflict_naming_the_property()
    {
        const string Base = "public class C\n{\n    public int X\n    {\n        get\n        {\n            return 1;\n        }\n    }\n}\n";
        var current = Base.Replace("return 1;", "return 2;", StringComparison.Ordinal);
        var incoming = Base.Replace("return 1;", "return 3;", StringComparison.Ordinal);

        var reason = ConflictText(Merge(Base, current, incoming));

        Assert.Contains("'X'", reason, StringComparison.Ordinal);
        Assert.Contains("line 7", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_add_distinct_enum_members_merge()
    {
        const string Base = "public enum E\n{\n    A,\n    B\n}\n";
        var current = Base.Replace("    B\n", "    B,\n    C\n", StringComparison.Ordinal);
        var incoming = Base.Replace("    B\n", "    B,\n    D\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Contains("C", text, StringComparison.Ordinal);
        Assert.Contains("D", text, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(text, "C"));
        Assert.Equal(1, CountOccurrences(text, "D"));
    }

    [Fact]
    public void Both_change_the_same_enum_member_value_conflict()
    {
        const string Base = "public enum E\n{\n    A = 1,\n    B = 2\n}\n";
        var current = Base.Replace("A = 1", "A = 10", StringComparison.Ordinal);
        var incoming = Base.Replace("A = 1", "A = 20", StringComparison.Ordinal);

        var reason = ConflictText(Merge(Base, current, incoming));

        Assert.Contains("'A'", reason, StringComparison.Ordinal);
        Assert.Contains("line 3", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void One_side_unchanged_takes_the_other_side_verbatim()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n}\n";
        var incoming = Base.Replace("    public int M1() => 1;\n", "    public int M1() => 1;\n    public int M2() => 2;\n", StringComparison.Ordinal);

        var result = Merge(Base, Base, incoming);

        Assert.True(result.Merged);
        Assert.Equal(incoming, result.Text);
    }

    [Fact]
    public void Both_sides_unchanged_return_the_base_text()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n}\n";

        var result = Merge(Base, Base, Base);

        Assert.True(result.Merged);
        Assert.Equal(Base, result.Text);
    }

    [Fact]
    public void Identical_changes_on_both_sides_merge_once()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n}\n";
        var changed = Base.Replace("public int M1() => 1;", "public int M1() => 1 + 2;", StringComparison.Ordinal);

        var result = Merge(Base, changed, changed);

        Assert.True(result.Merged);
        Assert.Equal(changed, result.Text);
        Assert.Equal(1, CountOccurrences(result.Text!, "public int M1() => 1 + 2;"));
    }

    [Fact]
    public void A_non_csharp_file_is_refused()
    {
        var result = AstThreeWayMerger.TryMerge("a\n", "b\n", "c\n", "Lib/notes.txt");

        var reason = ConflictText(result);
        Assert.Contains("Lib/notes.txt", reason, StringComparison.Ordinal);
        Assert.Contains("not a C# source file", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_text_is_refused_without_throwing()
    {
        var result = AstThreeWayMerger.TryMerge("public class C\n{\n}\n", null!, "public class C\n{\n}\n", "Lib/File.cs");

        var reason = ConflictText(result);
        Assert.Contains("missing", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unparseable_text_is_refused()
    {
        const string Base = "public class C\n{\n    public int M1() => 1;\n}\n";
        const string Broken = "public class C\n{\n    public void M()\n    {\n";

        var reason = ConflictText(Merge(Base, Base, Broken));

        Assert.Contains("does not parse", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_base_with_different_types_on_both_sides_merges_both()
    {
        var text = MergedText(Merge(string.Empty, "public class A\n{\n}\n", "public class B\n{\n}\n"));

        Assert.Contains("public class A", text, StringComparison.Ordinal);
        Assert.Contains("public class B", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Usings_members_and_statements_merge_together_and_the_result_parses()
    {
        const string Base = "using System;\n\npublic class C\n{\n    public void Register()\n    {\n        services.AddCore();\n    }\n\n    public int M1() => 1;\n}\n";
        var current = Base
            .Replace("using System;\n", "using System;\nusing System.Text;\n", StringComparison.Ordinal)
            .Replace("        services.AddCore();\n", "        services.AddCore();\n        services.AddLogging();\n", StringComparison.Ordinal)
            .Replace("    public int M1() => 1;\n", "    public int M1() => 1;\n    public int M2() => 2;\n", StringComparison.Ordinal);
        var incoming = Base
            .Replace("using System;\n", "using System;\nusing System.IO;\n", StringComparison.Ordinal)
            .Replace("        services.AddCore();\n", "        services.AddCore();\n        services.AddHealthChecks();\n", StringComparison.Ordinal)
            .Replace("    public int M1() => 1;\n", "    public int M1() => 1;\n    public int M3() => 3;\n", StringComparison.Ordinal);

        var text = MergedText(Merge(Base, current, incoming));

        Assert.Equal(["System", "System.IO", "System.Text"], UsingsOf(text));
        AssertAppearsInOrder(text, "services.AddCore();", "services.AddLogging();", "services.AddHealthChecks();");
        AssertAppearsInOrder(text, "int M1()", "int M2()", "int M3()");
        var tree = CSharpSyntaxTree.ParseText(text, cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain(tree.GetDiagnostics(TestContext.Current.CancellationToken), d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void The_merge_is_deterministic()
    {
        const string Base = "public class C\n{\n    public void Register()\n    {\n        services.AddCore();\n    }\n}\n";
        var current = Base.Replace("        services.AddCore();\n", "        services.AddCore();\n        services.AddLogging();\n", StringComparison.Ordinal);
        var incoming = Base.Replace("        services.AddCore();\n", "        services.AddCore();\n        services.AddHealthChecks();\n", StringComparison.Ordinal);

        var first = Merge(Base, current, incoming);
        var second = Merge(Base, current, incoming);

        Assert.True(first.Merged);
        Assert.Equal(first.Text, second.Text);
        Assert.Equal(first.ConflictReason, second.ConflictReason);

        const string ConflictBase = "public class C\n{\n    public int Add(int a, int b)\n    {\n        return a + b;\n    }\n}\n";
        var conflictCurrent = ConflictBase.Replace("return a + b;", "return a + b + 0;", StringComparison.Ordinal);
        var conflictIncoming = ConflictBase.Replace("return a + b;", "return a - b;", StringComparison.Ordinal);

        var firstConflict = Merge(ConflictBase, conflictCurrent, conflictIncoming);
        var secondConflict = Merge(ConflictBase, conflictCurrent, conflictIncoming);

        Assert.False(firstConflict.Merged);
        Assert.Equal(firstConflict.ConflictReason, secondConflict.ConflictReason);
        Assert.NotNull(firstConflict.ConflictReason);
    }
}

