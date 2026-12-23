using System.Text;
using System.Text.Json;

using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

// ============================================================
// 1. MAIN WORKFLOW
// ============================================================

if (args.Length == 0 || args[0] != "generate")
{
    Console.WriteLine(
        "Usage: InterfaceGenerator generate --target <ModelsFolderPath>"
    );
    return;
}

var targetArgument = GetArgument(args, "--target");

if (string.IsNullOrWhiteSpace(targetArgument))
{
    Console.WriteLine("Error: Missing --target argument.");
    return;
}

var targetPath = Path.GetFullPath(targetArgument);

if (!Directory.Exists(targetPath))
{
    Console.WriteLine($"Error: Target folder not found: {targetPath}");
    return;
}

var configPath = Path.Combine(targetPath, "inheritance.json");
var outputPath = Path.Combine(targetPath, "Interfaces");

if (!File.Exists(configPath))
{
    Console.WriteLine($"Error: inheritance.json not found: {configPath}");
    return;
}

// The Models folder is expected to be directly inside the project folder.
var projectDirectory = Directory.GetParent(targetPath)?.FullName;

if (projectDirectory is null)
{
    Console.WriteLine("Error: Cannot determine project directory.");
    return;
}

var projectFiles = Directory.GetFiles(
    projectDirectory,
    "*.csproj",
    SearchOption.TopDirectoryOnly
);

if (projectFiles.Length == 0)
{
    Console.WriteLine($"Error: No .csproj found in {projectDirectory}");
    return;
}

if (projectFiles.Length > 1)
{
    Console.WriteLine(
        $"Error: Multiple .csproj files found in {projectDirectory}. " +
        "The project file cannot be selected automatically."
    );
    return;
}

var projectPath = projectFiles[0];

Console.WriteLine("================================================");
Console.WriteLine(" Interface Generator");
Console.WriteLine("================================================");
Console.WriteLine($"Target  : {targetPath}");
Console.WriteLine($"Project : {projectPath}");
Console.WriteLine($"Config  : {configPath}");
Console.WriteLine($"Output  : {outputPath}");
Console.WriteLine();

// ============================================================
// 2. LOAD CONFIGURATION
// ============================================================

InheritanceConfig config;

try
{
    var json = await File.ReadAllTextAsync(configPath);

    config = JsonSerializer.Deserialize<InheritanceConfig>(
        json,
        new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }
    ) ?? throw new InvalidOperationException(
        "inheritance.json is empty or invalid."
    );
}
catch (Exception ex)
{
    Console.WriteLine($"Error reading configuration: {ex.Message}");
    return;
}

if (config.Types is null || config.Types.Count == 0)
{
    Console.WriteLine("Error: No types configured in inheritance.json.");
    return;
}

// ============================================================
// 3. REGISTER MSBUILD AND LOAD PROJECT
// ============================================================

try
{
    MSBuildLocator.RegisterDefaults();
}
catch (InvalidOperationException ex)
{
    Console.WriteLine($"Error registering MSBuild: {ex.Message}");
    return;
}

using var workspace = MSBuildWorkspace.Create();

workspace.RegisterWorkspaceFailedHandler(e =>
{
    Console.WriteLine(
        $"Workspace {e.Diagnostic.Kind}: {e.Diagnostic.Message}"
    );
});

Console.WriteLine("Loading project...");

Project project;

try
{
    project = await workspace.OpenProjectAsync(projectPath);
}
catch (Exception ex)
{
    Console.WriteLine($"Error loading project: {ex.Message}");
    return;
}

Console.WriteLine($"Project loaded: {project.Name}");

var compilation = await project.GetCompilationAsync();

if (compilation is null)
{
    Console.WriteLine("Error: Unable to create compilation.");
    return;
}

// ============================================================
// 4. ANALYZE CLASSES IN TARGET FOLDER
// ============================================================

Console.WriteLine();
Console.WriteLine("Analyzing Models...");

var classes = new List<INamedTypeSymbol>();

FindClasses(
    compilation.GlobalNamespace,
    classes,
    targetPath
);

Console.WriteLine($"Classes found: {classes.Count}");

var classLookup = classes
    .GroupBy(x => x.Name, StringComparer.Ordinal)
    .ToDictionary(
        group => group.Key,
        group => group.ToList(),
        StringComparer.Ordinal
    );

// ============================================================
// 5. RESOLVE CONFIGURATION
// ============================================================

var typeLookup = new Dictionary<string, ResolvedType>(
    StringComparer.Ordinal
);

var interfaceNames = new HashSet<string>(
    StringComparer.Ordinal
);

foreach (var item in config.Types)
{
    if (string.IsNullOrWhiteSpace(item.Class) ||
        string.IsNullOrWhiteSpace(item.Interface))
    {
        Console.WriteLine("Error: Class and Interface are required.");
        return;
    }

    if (!interfaceNames.Add(item.Interface))
    {
        Console.WriteLine($"Error: Duplicate interface name: {item.Interface}");
        return;
    }

    if (!classLookup.TryGetValue(item.Class, out var matches))
    {
        Console.WriteLine($"Error: Class not found in Models folder: {item.Class}");
        return;
    }

    if (matches.Count != 1)
    {
        Console.WriteLine(
            $"Error: Ambiguous class name '{item.Class}'. " +
            "Use unique class names in the configuration."
        );
        return;
    }

    typeLookup.Add(
        item.Class,
        new ResolvedType
        {
            ClassName = item.Class,
            InterfaceName = item.Interface,
            Parents = item.Parents ?? new List<string>(),
            ClassSymbol = matches[0]
        }
    );
}

// Validate parent references and duplicate parents.

foreach (var item in typeLookup.Values)
{
    foreach (var parent in item.Parents)
    {
        if (!typeLookup.ContainsKey(parent))
        {
            Console.WriteLine(
                $"Error: Parent '{parent}' of '{item.ClassName}' " +
                "does not exist in inheritance.json."
            );
            return;
        }
    }

    if (item.Parents.Distinct(StringComparer.Ordinal).Count() !=
        item.Parents.Count)
    {
        Console.WriteLine(
            $"Error: Duplicate parent in '{item.ClassName}'."
        );
        return;
    }
}

// ============================================================
// 6. VALIDATE CIRCULAR INHERITANCE
// ============================================================

Console.WriteLine();
Console.WriteLine("Validating inheritance...");

var visited = new HashSet<string>(StringComparer.Ordinal);
var active = new HashSet<string>(StringComparer.Ordinal);

foreach (var item in typeLookup.Values)
{
    if (!ValidateInheritance(
        item.ClassName,
        typeLookup,
        visited,
        active,
        out var cycle))
    {
        Console.WriteLine($"Error: Circular inheritance detected: {cycle}");
        return;
    }
}

Console.WriteLine("Inheritance validation passed.");

// ============================================================
// 7. RESOLVE EFFECTIVE PROPERTIES AND CHECK CONFLICTS
// ============================================================

// Effective properties include properties inherited from all ancestors.
// They are used for validation and for resolving descendants.
// They are NOT all emitted into each interface, because C# interface
// inheritance already exposes the inherited members.

Console.WriteLine();
Console.WriteLine("Resolving properties...");

var resolvedProperties = new Dictionary<string, List<PropertyInfo>>(
    StringComparer.Ordinal
);

foreach (var item in typeLookup.Values)
{
    if (!ResolveProperties(
        item,
        typeLookup,
        resolvedProperties,
        out var error))
    {
        Console.WriteLine($"Error: {error}");
        return;
    }

    Console.WriteLine(
        $"{item.InterfaceName}: " +
        $"{resolvedProperties[item.ClassName].Count} effective properties"
    );
}

// ============================================================
// 8. GENERATE INTERFACES
// ============================================================

Console.WriteLine();
Console.WriteLine("Generating interfaces...");

Directory.CreateDirectory(outputPath);

foreach (var item in typeLookup.Values)
{
    // Only generate properties declared by this class which are not
    // already provided by its parent interfaces.
    var propertiesToGenerate = GetPropertiesToGenerate(
        item,
        typeLookup,
        resolvedProperties
    );

    var code = GenerateInterface(
        item,
        typeLookup,
        propertiesToGenerate
    );

    var filePath = Path.Combine(
        outputPath,
        $"{item.InterfaceName}.cs"
    );

    await File.WriteAllTextAsync(
        filePath,
        code,
        new UTF8Encoding(false)
    );

    Console.WriteLine(
        $"Generated: {item.InterfaceName}.cs " +
        $"({propertiesToGenerate.Count} declared properties)"
    );
}

// ============================================================
// 9. COMPLETED
// ============================================================

Console.WriteLine();
Console.WriteLine("================================================");
Console.WriteLine(" Interface Generation Completed");
Console.WriteLine("================================================");
Console.WriteLine($"Total interfaces: {typeLookup.Count}");
Console.WriteLine($"Output: {outputPath}");


// ============================================================
// HELPER METHODS
// All local functions must be placed before type declarations
// when using top-level statements.
// ============================================================

static string? GetArgument(string[] arguments, string name)
{
    var index = Array.IndexOf(arguments, name);

    if (index < 0 || index + 1 >= arguments.Length)
        return null;

    return arguments[index + 1];
}

static void FindClasses(
    INamespaceSymbol namespaceSymbol,
    List<INamedTypeSymbol> result,
    string targetPath)
{
    foreach (var type in namespaceSymbol.GetTypeMembers())
    {
        if (type.TypeKind != TypeKind.Class || type.IsImplicitlyDeclared)
            continue;

        var isInTargetFolder = type.DeclaringSyntaxReferences.Any(reference =>
        {
            var filePath = reference.SyntaxTree.FilePath;

            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            var fullPath = Path.GetFullPath(filePath);
            var relativePath = Path.GetRelativePath(targetPath, fullPath);

            return !Path.IsPathRooted(relativePath) &&
                   relativePath != "." &&
                   relativePath != ".." &&
                   !relativePath.StartsWith(
                       ".." + Path.DirectorySeparatorChar,
                       StringComparison.Ordinal
                   ) &&
                   !relativePath.StartsWith(
                       ".." + Path.AltDirectorySeparatorChar,
                       StringComparison.Ordinal
                   );
        });

        if (isInTargetFolder)
            result.Add(type);
    }

    foreach (var child in namespaceSymbol.GetNamespaceMembers())
    {
        FindClasses(child, result, targetPath);
    }
}

static bool ValidateInheritance(
    string className,
    Dictionary<string, ResolvedType> lookup,
    HashSet<string> visited,
    HashSet<string> active,
    out string cycle)
{
    cycle = string.Empty;

    if (active.Contains(className))
    {
        cycle = className;
        return false;
    }

    if (visited.Contains(className))
        return true;

    active.Add(className);

    foreach (var parent in lookup[className].Parents)
    {
        if (!ValidateInheritance(
            parent,
            lookup,
            visited,
            active,
            out cycle))
        {
            cycle = $"{className} -> {cycle}";
            return false;
        }
    }

    active.Remove(className);
    visited.Add(className);

    return true;
}

static bool ResolveProperties(
    ResolvedType item,
    Dictionary<string, ResolvedType> lookup,
    Dictionary<string, List<PropertyInfo>> cache,
    out string error)
{
    error = string.Empty;

    if (cache.ContainsKey(item.ClassName))
        return true;

    var inherited = new Dictionary<string, PropertyInfo>(
        StringComparer.Ordinal
    );

    // Merge effective properties from all direct parents.
    foreach (var parentName in item.Parents)
    {
        if (!ResolveProperties(
            lookup[parentName],
            lookup,
            cache,
            out error))
        {
            return false;
        }

        foreach (var property in cache[parentName])
        {
            if (inherited.TryGetValue(property.Name, out var existing))
            {
                if (!AreCompatible(existing, property))
                {
                    error =
                        $"Property conflict '{property.Name}' in " +
                        $"'{item.ClassName}'. It is inherited from " +
                        $"'{existing.DeclaredBy}' and '{property.DeclaredBy}' " +
                        "with incompatible definitions.";

                    return false;
                }

                // Identical property signatures from a diamond path
                // or from separate parent branches are represented once.
                continue;
            }

            inherited.Add(property.Name, property);
        }
    }

    var ownProperties = GetOwnProperties(item);
    var effective = new Dictionary<string, PropertyInfo>(
        inherited,
        StringComparer.Ordinal
    );

    foreach (var property in ownProperties)
    {
        if (effective.TryGetValue(property.Name, out var inheritedProperty))
        {
            if (!AreCompatible(inheritedProperty, property))
            {
                error =
                    $"Property conflict '{property.Name}' in " +
                    $"'{item.ClassName}'. Parent definition from " +
                    $"'{inheritedProperty.DeclaredBy}' has type " +
                    $"'{inheritedProperty.Type}', while the class declares " +
                    $"'{property.Type}' or different accessors.";

                return false;
            }

            // Same property signature: keep the inherited definition.
            continue;
        }

        effective.Add(property.Name, property);
    }

    cache[item.ClassName] = effective.Values
        .OrderBy(property => property.Name, StringComparer.Ordinal)
        .ToList();

    return true;
}

static List<PropertyInfo> GetOwnProperties(ResolvedType item)
{
    var result = new List<PropertyInfo>();

    foreach (var property in item.ClassSymbol
        .GetMembers()
        .OfType<IPropertySymbol>())
    {
        if (property.IsStatic ||
            property.IsIndexer ||
            property.IsImplicitlyDeclared ||
            property.DeclaredAccessibility != Accessibility.Public)
        {
            continue;
        }

        var hasGetter =
            property.GetMethod?.DeclaredAccessibility == Accessibility.Public;

        var hasSetter =
            property.SetMethod?.DeclaredAccessibility == Accessibility.Public;

        if (!hasGetter && !hasSetter)
            continue;

        var typeName = property.Type.ToDisplayString(
            SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
                SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
                SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
            )
        );

        var declarationKey = string.Join(
            "|",
            item.ClassName,
            property.Name,
            typeName
        );

        result.Add(new PropertyInfo
        {
            Name = property.Name,
            Type = typeName,
            HasGetter = hasGetter,
            HasSetter = hasSetter,
            IsInitOnly = property.SetMethod?.IsInitOnly == true,
            DeclaredBy = item.ClassName,
            DeclarationKey = declarationKey
        });
    }

    return result;
}

static List<PropertyInfo> GetPropertiesToGenerate(
    ResolvedType item,
    Dictionary<string, ResolvedType> lookup,
    Dictionary<string, List<PropertyInfo>> resolvedProperties)
{
    var inherited = new Dictionary<string, PropertyInfo>(
        StringComparer.Ordinal
    );

    foreach (var parentName in item.Parents)
    {
        foreach (var property in resolvedProperties[parentName])
        {
            // Conflicts have already been checked by ResolveProperties.
            inherited.TryAdd(property.Name, property);
        }
    }

    var result = new List<PropertyInfo>();

    foreach (var ownProperty in GetOwnProperties(item))
    {
        // If an identical property is already exposed by a parent
        // interface, do not redeclare it in the child interface.
        if (inherited.TryGetValue(ownProperty.Name, out var parentProperty) &&
            AreCompatible(parentProperty, ownProperty))
        {
            continue;
        }

        result.Add(ownProperty);
    }

    return result
        .OrderBy(property => property.Name, StringComparer.Ordinal)
        .ToList();
}

static bool AreCompatible(PropertyInfo a, PropertyInfo b)
{
    return a.Name == b.Name &&
           a.Type == b.Type &&
           a.HasGetter == b.HasGetter &&
           a.HasSetter == b.HasSetter &&
           a.IsInitOnly == b.IsInitOnly;
}

static string GenerateInterface(
    ResolvedType item,
    Dictionary<string, ResolvedType> lookup,
    List<PropertyInfo> properties)
{
    var builder = new StringBuilder();

    var namespaceName = item.ClassSymbol
        .ContainingNamespace
        .IsGlobalNamespace
            ? null
            : item.ClassSymbol.ContainingNamespace.ToDisplayString();

    builder.AppendLine("// <auto-generated />");
    builder.AppendLine("// Generated by InterfaceGenerator");
    builder.AppendLine();
    builder.AppendLine("#nullable enable");
    builder.AppendLine();

    if (!string.IsNullOrWhiteSpace(namespaceName))
    {
        builder.AppendLine($"namespace {namespaceName};");
        builder.AppendLine();
    }

    builder.Append($"public interface {item.InterfaceName}");

    if (item.Parents.Count > 0)
    {
        var parentInterfaces = item.Parents.Select(parent =>
            GetQualifiedInterfaceName(lookup[parent])
        );

        builder.AppendLine();
        builder.Append("    : ");
        builder.Append(string.Join(", ", parentInterfaces));
    }

    builder.AppendLine();
    builder.AppendLine("{");

    foreach (var property in properties)
    {
        builder.Append("    ");
        builder.Append(property.Type);
        builder.Append(' ');
        builder.Append(property.Name);
        builder.Append(" { ");

        if (property.HasGetter)
            builder.Append("get; ");

        if (property.HasSetter)
            builder.Append(property.IsInitOnly ? "init; " : "set; ");

        builder.AppendLine("}");
    }

    builder.AppendLine("}");

    return builder.ToString();
}

static string GetQualifiedInterfaceName(ResolvedType item)
{
    var namespaceName = item.ClassSymbol
        .ContainingNamespace
        .IsGlobalNamespace
            ? null
            : item.ClassSymbol.ContainingNamespace.ToDisplayString();

    return string.IsNullOrWhiteSpace(namespaceName)
        ? item.InterfaceName
        : $"global::{namespaceName}.{item.InterfaceName}";
}


// ============================================================
// MODEL DECLARATIONS
// Keep all type declarations at the end of this file.
// ============================================================

class InheritanceConfig
{
    public List<TypeConfig> Types { get; set; } = new();
}

class TypeConfig
{
    public string Class { get; set; } = string.Empty;

    public string Interface { get; set; } = string.Empty;

    public List<string> Parents { get; set; } = new();
}

class ResolvedType
{
    public string ClassName { get; set; } = string.Empty;

    public string InterfaceName { get; set; } = string.Empty;

    public List<string> Parents { get; set; } = new();

    public INamedTypeSymbol ClassSymbol { get; set; } = null!;
}

class PropertyInfo
{
    public string Name { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public bool HasGetter { get; set; }

    public bool HasSetter { get; set; }

    public bool IsInitOnly { get; set; }

    public string DeclaredBy { get; set; } = string.Empty;

    public string DeclarationKey { get; set; } = string.Empty;
}
