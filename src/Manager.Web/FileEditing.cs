using Manager.Core.Files;

namespace Manager.Web;

/// <summary>Writes files that the page changes, but not while the mods change or SPT starts or stops.</summary>
internal sealed class FileWrites(OperationGate gate, StartGuard guard)
{
    public async Task<T> RunAsync<T>(Func<T> write)
    {
        T? result = default;
        await gate.Begin(Operation.Edit(), guard.RefuseWhileUndoIsUnfinished, _ =>
        {
            result = write();
            return Task.CompletedTask;
        });
        return result!;
    }
}

/// <summary>Editing files on the page.</summary>
internal interface IFileEditing
{
    IReadOnlyList<EditableGroup> List();
    FileText Read(string path);
    Task<FileText> SaveAsync(string path, string text, string version);
    Task<FileText> UndoAsync(string path, string version);
}

internal sealed class FileEditing(FileEditor editor, FileWrites writes) : IFileEditing
{
    public IReadOnlyList<EditableGroup> List() => editor.List();

    public FileText Read(string path) => editor.Read(path);

    public Task<FileText> SaveAsync(string path, string text, string version) => writes.RunAsync(() => editor.Save(path, text, version));

    public Task<FileText> UndoAsync(string path, string version) => writes.RunAsync(() => editor.Undo(path, version));
}
