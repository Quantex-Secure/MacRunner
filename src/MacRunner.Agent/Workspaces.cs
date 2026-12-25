using System.Text.RegularExpressions;
using MacRunner.Core;

namespace MacRunner.Agent;

/// <summary>Maps workspace names to folders under the workspace root, and refuses anything that would land outside it.</summary>
public sealed partial class Workspaces
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")]
    private static partial Regex ValidName();

    public Workspaces(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    /// <summary>True for a name that is safe to use as one folder: no separators and no way up.</summary>
    public static bool IsValidName(string? name) =>
        name is not null && ValidName().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);

    public string Folder(string name)
    {
        if (!IsValidName(name))
            throw new InvalidRequestException("A workspace name is 1 to 64 letters, digits, dots, dashes or underscores.");
        return Path.Combine(Root, name);
    }

    /// <summary>A folder inside a workspace. An empty sub-folder means the workspace itself.</summary>
    public string Resolve(string name, string? subfolder)
    {
        string workspace = Folder(name);
        if (string.IsNullOrWhiteSpace(subfolder)) return workspace;
        if (Path.IsPathRooted(subfolder)) throw new InvalidRequestException("The sub-folder must be relative to the workspace.");

        string full = Path.GetFullPath(Path.Combine(workspace, subfolder));
        if (!full.StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidRequestException("The sub-folder leads outside the workspace.");
        return full;
    }
}
