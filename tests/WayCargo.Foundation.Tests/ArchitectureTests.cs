using System.Xml.Linq;

namespace WayCargo.Foundation.Tests;

public sealed class ArchitectureTests
{
    [Fact]
    public void ProjectReferencesRespectModuleBoundariesAndFormADag()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "WayCargo.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var solutions = XDocument.Load(Path.Combine(root.FullName, "WayCargo.slnx"));
        var projects = solutions.Descendants("Project")
            .Select(project => Path.GetFullPath(project.Attribute("Path")!.Value, root.FullName))
            .ToDictionary(static path => path, static path => XDocument.Load(path), StringComparer.OrdinalIgnoreCase);

        foreach (string project in Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.csproj",
            SearchOption.AllDirectories))
        {
            Assert.Contains(project, projects.Keys, StringComparer.OrdinalIgnoreCase);
        }

        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string project in projects.Keys)
        {
            Visit(project);
        }

        void Visit(string project)
        {
            if (visited.Contains(project))
            {
                return;
            }

            Assert.True(visiting.Add(project), $"Circular project reference to {project}");
            Assert.True(projects.TryGetValue(project, out var xml), $"Unlisted project {project}");

            string[] owner = Path.GetFileNameWithoutExtension(project).Split('.');
            bool isContract = owner[^1] == "Contracts";
            if (isContract)
            {
                Assert.Empty(xml.Descendants("PackageReference"));
                Assert.Empty(xml.Descendants("FrameworkReference"));
            }

            foreach (var reference in xml.Descendants("ProjectReference"))
            {
                string target = Path.GetFullPath(reference.Attribute("Include")!.Value.Replace('\\', '/'),
                    Path.GetDirectoryName(project)!);
                string[] dependency = Path.GetFileNameWithoutExtension(target).Split('.');

                if (isContract)
                {
                    Assert.True(dependency[^1] == "Contracts" ||
                        (dependency[1] == "BuildingBlocks" && dependency[^1] is "Domain" or "Application"),
                        $"{project} references {target}.");
                }

                bool sourceIsModule = Path.GetRelativePath(root.FullName, project)
                    .StartsWith(Path.Combine("src", "Modules") + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                bool targetIsModule = Path.GetRelativePath(root.FullName, target)
                    .StartsWith(Path.Combine("src", "Modules") + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                if (sourceIsModule && targetIsModule && owner[1] != dependency[1])
                {
                    Assert.Equal("Contracts", dependency[^1]);
                }

                Visit(target);
            }

            visiting.Remove(project);
            visited.Add(project);
        }
    }
}
