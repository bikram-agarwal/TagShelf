using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TagShelf.App.Resources;

namespace TagShelf.App.Shell;

public static class MultiFolderPickerHelper
{
    public static async Task<IReadOnlyList<string>> PickFoldersAsync(XamlRoot xamlRoot)
    {
        var treeView = new TreeView
        {
            SelectionMode = TreeViewSelectionMode.Multiple,
            MaxHeight = 380
        };

        var rootPaths = GetInitialRoots();
        foreach (var path in rootPaths)
        {
            treeView.RootNodes.Add(CreateNode(path));
        }

        treeView.Expanding += (sender, args) =>
        {
            var node = args.Node;
            if (!node.HasUnrealizedChildren || node.Children.Count > 0) return;

            node.HasUnrealizedChildren = false;
            if (node.Content is not FolderNodeData data) return;

            bool parentWasSelected = sender.SelectedNodes.Contains(node);
            foreach (var subdir in GetSubdirectories(data.FullPath))
            {
                var childNode = CreateNode(subdir);
                node.Children.Add(childNode);
                if (parentWasSelected)
                {
                    sender.SelectedNodes.Add(childNode);
                }
            }
        };

        var panel = new StackPanel { Spacing = 10, Width = 500 };
        panel.Children.Add(new TextBlock
        {
            Text = "Expand folders to any depth and check the ones you want to search (checked folders include their subfolders):",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(treeView);

        var dialog = new ContentDialog
        {
            Title = "Select Folders",
            Content = panel,
            PrimaryButtonText = "Add Selected",
            CloseButtonText = Strings.CommonCancel,
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = xamlRoot
        };

        treeView.SelectionChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = treeView.SelectedNodes.Count > 0;
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return Array.Empty<string>();
        }

        var selectedSet = new HashSet<TreeViewNode>(treeView.SelectedNodes);
        var results = new List<string>();
        CollectSelectedRoots(treeView.RootNodes, selectedSet, results);
        return results;
    }

    private static List<string> GetInitialRoots()
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            string full = Path.GetFullPath(path);
            if (seen.Add(full)) roots.Add(full);
        }

        TryAdd(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        TryAdd(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        TryAdd(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        TryAdd(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady)
                {
                    TryAdd(drive.RootDirectory.FullName);
                }
            }
            catch
            {
                // Skip inaccessible drives.
            }
        }

        return roots;
    }

    private sealed record FolderNodeData(string FullPath, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private static TreeViewNode CreateNode(string fullPath)
    {
        string name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) name = fullPath;

        return new TreeViewNode
        {
            Content = new FolderNodeData(fullPath, name),
            HasUnrealizedChildren = HasSubdirectories(fullPath),
            IsExpanded = false
        };
    }

    private static void CollectSelectedRoots(
        IList<TreeViewNode> nodes,
        HashSet<TreeViewNode> selectedSet,
        List<string> results)
    {
        foreach (var node in nodes)
        {
            if (node.Content is not FolderNodeData data) continue;

            if (selectedSet.Contains(node) && !HasUnselectedChild(node, selectedSet))
            {
                results.Add(data.FullPath);
            }
            else if (node.Children.Count > 0)
            {
                CollectSelectedRoots(node.Children, selectedSet, results);
            }
        }
    }

    private static bool HasUnselectedChild(TreeViewNode node, HashSet<TreeViewNode> selectedSet)
    {
        foreach (var child in node.Children)
        {
            if (!selectedSet.Contains(child) || HasUnselectedChild(child, selectedSet))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsVisibleFolder(string path)
    {
        string name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name) || name.StartsWith('.')) return false;

        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.System) != 0) return false;
        }
        catch
        {
            return false;
        }

        return true;
    }

    private static bool HasSubdirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).Any(IsVisibleFolder);
        }
        catch
        {
            return false;
        }
    }

    private static string[] GetSubdirectories(string path)
    {
        try
        {
            return Directory.GetDirectories(path)
                .Where(IsVisibleFolder)
                .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }
}
