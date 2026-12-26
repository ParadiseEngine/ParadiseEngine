using System.Text;
using System.Text.RegularExpressions;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The top-level declarations of a Slang header, one canonical line each, which the shader API records
/// (<c>Shaders/ShaderApi/v*.txt</c>) are compared with.</summary>
/// <remarks>A struct is its name and fields in order, a function its return type, name and parameter types, a
/// binding its slot and type, a constant its type and name, a macro with a value its name, whether or not it takes
/// arguments. Comments, attributes,
/// semantics, parameter names, initializers and bodies are left out, and so are <c>extension</c> blocks, where the
/// deprecated shims live. Not a Slang parser: it reads the subset the PBR headers are written in.</remarks>
internal static partial class ShaderApiDeclarations
{
    public static SortedSet<string> Extract(string source)
    {
        var declarations = new SortedSet<string>(StringComparer.Ordinal);
        var code = new StringBuilder();
        foreach (var line in StripComments(source).Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith('#'))
            {
                code.Append(line).Append('\n');
                continue;
            }

            if (DefineWithValue().Match(trimmed) is { Success: true } define)
                declarations.Add("#define " + define.Groups[1].Value);
        }

        var text = code.ToString();
        var head = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '{' && IsInitializer(head.ToString()))
            {
                var end = ClosingBrace(text, i);
                head.Append(text, i, end - i + 1);
                i = end;
            }
            else if (c == '{')
            {
                var end = ClosingBrace(text, i);
                Declare(head.ToString(), text[(i + 1)..end], declarations);
                head.Clear();
                i = end;
                if (i + 1 < text.Length && NextNonSpace(text, i + 1) is var next && next < text.Length && text[next] == ';') i = next;
            }
            else if (c == ';')
            {
                Declare(head.ToString(), null, declarations);
                head.Clear();
            }
            else
            {
                head.Append(c);
            }
        }

        return declarations;
    }

    private static void Declare(string head, string? body, SortedSet<string> declarations)
    {
        var binding = VkBinding().Match(head);
        var declaration = Normalize(StripAttributes(head));
        if (declaration.Length == 0 || declaration.StartsWith("extension ", StringComparison.Ordinal)) return;

        if (body is not null && declaration.StartsWith("struct ", StringComparison.Ordinal))
        {
            var fields = new List<string>();
            foreach (var member in SplitTopLevel(body, ';'))
            {
                var field = Normalize(StripSemantic(StripAttributes(member)));
                if (field.Length == 0 || field.Contains('(') || field.Contains('{')) continue;
                fields.Add(field + ";");
            }

            declarations.Add(fields.Count == 0 ? $"{declaration} {{ }}" : $"{declaration} {{ {string.Join(" ", fields)} }}");
            return;
        }

        if (body is not null)
        {
            var open = declaration.IndexOf('(');
            if (open < 0) return;
            var close = declaration.LastIndexOf(')');
            var parameters = SplitTopLevel(declaration[(open + 1)..close], ',')
                .Select(parameter => ParameterType(StripSemantic(parameter)))
                .Where(type => type.Length > 0);
            declarations.Add($"{declaration[..open]}({string.Join(", ", parameters)})");
            return;
        }

        var equals = declaration.IndexOf('=');
        if (equals >= 0) declaration = declaration[..equals].TrimEnd();
        declarations.Add(binding.Success
            ? $"binding({binding.Groups[1].Value}, {binding.Groups[2].Value}) {declaration}"
            : declaration);
    }

    /// <summary>A parameter without its name and default: what a caller's argument must be.</summary>
    private static string ParameterType(string parameter)
    {
        var equals = parameter.IndexOf('=');
        var declared = Normalize(equals < 0 ? parameter : parameter[..equals]);
        var name = declared.LastIndexOf(' ');
        return name < 0 ? declared : declared[..name];
    }

    private static string StripComments(string source)
    {
        var text = new StringBuilder(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '"')
            {
                var end = i + 1;
                while (end < source.Length && source[end] != '"') end += source[end] == '\\' ? 2 : 1;
                text.Append(source, i, Math.Min(end, source.Length - 1) - i + 1);
                i = end;
            }
            else if (source[i] == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                while (i < source.Length && source[i] != '\n') i++;
                text.Append('\n');
            }
            else if (source[i] == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                text.Append(' ');
                i = end < 0 ? source.Length : end + 1;
            }
            else
            {
                text.Append(source[i]);
            }
        }

        return text.ToString();
    }

    /// <summary>Removes the leading <c>[...]</c> and <c>[[...]]</c> attributes of a declaration.</summary>
    private static string StripAttributes(string declaration)
    {
        var text = declaration.TrimStart();
        while (text.StartsWith('['))
        {
            var depth = 0;
            var end = 0;
            for (; end < text.Length; end++)
            {
                if (text[end] == '[') depth++;
                else if (text[end] == ']' && --depth == 0) break;
                else if (text[end] == '"')
                {
                    end++;
                    while (end < text.Length && text[end] != '"') end++;
                }
            }

            text = text[Math.Min(end + 1, text.Length)..].TrimStart();
        }

        return text;
    }

    /// <summary>Removes a trailing <c>: SEMANTIC</c>, which a field or parameter may carry.</summary>
    private static string StripSemantic(string declaration) => Semantic().Replace(declaration, "");

    private static IEnumerable<string> SplitTopLevel(string text, char separator)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '(' or '{' or '[' or '<':
                    depth++;
                    break;
                case ')' or '}' or ']' or '>' when depth > 0:
                    depth--;
                    break;
                default:
                    if (text[i] == separator && depth == 0)
                    {
                        yield return text[start..i];
                        start = i + 1;
                    }

                    break;
            }

            if (text[i] == '}' && depth == 0 && separator == ';')
            {
                yield return text[start..(i + 1)];
                start = i + 1;
            }
        }

        if (start < text.Length) yield return text[start..];
    }

    private static int ClosingBrace(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}' && --depth == 0) return i;
        }

        throw new FormatException($"Unbalanced brace at {open}.");
    }

    /// <summary>Whether a declaration's <c>{</c> opens an initializer (<c>= {</c>) rather than a body.</summary>
    private static bool IsInitializer(string head)
    {
        var depth = 0;
        foreach (var c in head)
        {
            if (c is '(' or '[') depth++;
            else if (c is ')' or ']') depth--;
            else if (c == '=' && depth == 0) return true;
        }

        return false;
    }

    private static int NextNonSpace(string text, int from)
    {
        while (from < text.Length && char.IsWhiteSpace(text[from])) from++;
        return from;
    }

    private static string Normalize(string text)
    {
        var collapsed = Whitespace().Replace(text, " ").Trim();
        collapsed = SpaceBeforeBracket().Replace(collapsed, "$1");
        collapsed = SpaceAfterOpening().Replace(collapsed, "$1");
        return Comma().Replace(collapsed, ", ");
    }

    [GeneratedRegex(@"^#\s*define\s+([A-Za-z_]\w*)(?:\([^)]*\))?\s+\S")]
    private static partial Regex DefineWithValue();

    [GeneratedRegex(@"\[\[\s*vk::binding\(\s*(\d+)\s*,\s*(\d+)\s*\)\s*\]\]")]
    private static partial Regex VkBinding();

    [GeneratedRegex(@"\s*:\s*[A-Za-z_]\w*\s*$")]
    private static partial Regex Semantic();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\s+([(<\[)>\]])")]
    private static partial Regex SpaceBeforeBracket();

    [GeneratedRegex(@"([(<\[])\s+")]
    private static partial Regex SpaceAfterOpening();

    [GeneratedRegex(@"\s*,\s*")]
    private static partial Regex Comma();
}
