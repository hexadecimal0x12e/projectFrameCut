using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Render.VectorContent;
using System.Text.Json;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class RenderBackendService
{
    private static ImportVectorFileResponse ImportVectorFile(ImportVectorFileRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FilePath)) throw new ArgumentException("FilePath is required.");
        var path = Path.GetFullPath(request.FilePath);
        if (!File.Exists(path)) throw new FileNotFoundException("Vector file not found.", path);
        IReadOnlyList<IVectorComponent> components;
        if (Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase))
        {
            components = SvgComponentImporter.Import(path);
        }
        else
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var restored = new List<IVectorComponent>();
            if (json.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var element in json.RootElement.EnumerateArray())
                    restored.Add(VectorComponentSerializer.Restore(element));
            else if (json.RootElement.ValueKind == JsonValueKind.Object)
                restored.Add(VectorComponentSerializer.Restore(json.RootElement));
            else
                throw new InvalidDataException("Vector file must contain a component object or array.");
            components = restored;
        }
        if (components.Count == 0) throw new InvalidDataException("The vector file contains no components.");
        return new()
        {
            ComponentsJson = VectorComponentSerializer.Serialize(components),
            Name = string.IsNullOrWhiteSpace(request.Name)
                ? (components.Count == 1 ? components[0].Name : Path.GetFileNameWithoutExtension(path))
                : request.Name.Trim(),
        };
    }
}
