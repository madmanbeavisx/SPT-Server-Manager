using Manager.Core.Files;

namespace Manager.Web;

/// <summary>Editing files on the page. Nothing is written while the mods change or SPT starts or stops.</summary>
internal interface IFileEditing
{
    IReadOnlyList<EditableGroup> List();
    FileText Read(string path);
    Task<FileText> SaveAsync(string path, string text, string version);
    Task<FileText> UndoAsync(string path, string version);
}

internal sealed class FileEditing(FileEditor editor, OperationGate gate, StartGuard guard) : IFileEditing
{
    public IReadOnlyList<EditableGroup> List() => editor.List();

    public FileText Read(string path) => editor.Read(path);

    public Task<FileText> SaveAsync(string path, string text, string version) => WriteAsync(() => editor.Save(path, text, version));

    public Task<FileText> UndoAsync(string path, string version) => WriteAsync(() => editor.Undo(path, version));

    private async Task<FileText> WriteAsync(Func<FileText> write)
    {
        FileText? result = null;
        await gate.Begin(Operation.Edit(), guard.RefuseWhileUndoIsUnfinished, _ =>
        {
            result = write();
            return Task.CompletedTask;
        });
        return result!;
    }
}
