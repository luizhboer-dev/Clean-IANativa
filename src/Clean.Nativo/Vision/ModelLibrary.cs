namespace Clean.Desktop.Vision;

internal sealed record ModelEntry(string Name, string Path);

// Gerencia a pasta "models" do app (%LocalAppData%\Clean Emulador\models): lista, importa e recarrega os
// .onnx disponíveis pra trocar de modelo na hora, sem reiniciar o app.
internal sealed class ModelLibrary(string directory)
{
    public string Directory { get; } = directory;

    public void Ensure() => System.IO.Directory.CreateDirectory(Directory);

    // Lista os .onnx da pasta (por nome). Inclui o modelo atual mesmo que esteja fora dela (ex.: Downloads),
    // pra ele continuar aparecendo e selecionável no dropdown.
    public IReadOnlyList<ModelEntry> List(string? currentPath = null)
    {
        Ensure();
        var entries = new List<ModelEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in System.IO.Directory
            .EnumerateFiles(Directory, "*.onnx")
            .OrderBy(p => System.IO.Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
        {
            entries.Add(new ModelEntry(System.IO.Path.GetFileName(file), file));
            seen.Add(file);
        }
        if (!string.IsNullOrWhiteSpace(currentPath) && File.Exists(currentPath) && !seen.Contains(currentPath))
            entries.Insert(0, new ModelEntry(System.IO.Path.GetFileName(currentPath), currentPath));
        return entries;
    }

    // Caminho do primeiro modelo da pasta, ou null se vazia.
    public string? First()
    {
        var list = List();
        return list.Count > 0 ? list[0].Path : null;
    }

    // Copia um .onnx pra pasta models e devolve o caminho final.
    public string Import(string sourcePath)
    {
        Ensure();
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Arquivo não encontrado.", sourcePath);
        if (!string.Equals(System.IO.Path.GetExtension(sourcePath), ".onnx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Selecione um arquivo .onnx.");
        string dest = System.IO.Path.Combine(Directory, System.IO.Path.GetFileName(sourcePath));
        if (!string.Equals(dest, sourcePath, StringComparison.OrdinalIgnoreCase))
            File.Copy(sourcePath, dest, overwrite: true);
        return dest;
    }
}
