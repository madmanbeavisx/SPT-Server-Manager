namespace Manager.Web;

/// <summary>Something that is being done, and the answer to whoever wants to do something else meanwhile.</summary>
/// <param name="by">What it is or who wants it, for news about SPT.</param>
internal sealed class Operation(bool isChange, string refusal, string? by = null)
{
    private volatile string? _step;

    /// <summary>Whether the page shows it as busy: the start and mod changes, but not the server buttons.</summary>
    public bool IsChange => isChange;
    public string Refusal => refusal;
    public string? By => by;

    /// <summary>What is being done right now, unless the change itself knows better.</summary>
    public string? Step { get => _step; set => _step = value; }

    public static Operation Startup() => new(true, "The manager is still starting. Try again when that is done.");
    public static Operation Change() => new(true, "The mods are being changed. Try again when that is done.", "a mod change");
    public static Operation PanelUpdate() => new(true, "The panel is being updated. Try again when that is done.", "an update of the panel");
    public static Operation SptUpdate() => new(true, "SPT is being updated. Try again when that is done.", "an update of SPT");
    public static Operation Edit() => new(false, "A file is being saved. Try again in a moment.");
    public static Operation Headless() => new(false, "A headless client is being changed. Try again in a moment.");
    public static Operation Button(string by = "the panel") => new(false, "SPT is being started or stopped. Try again when that is done.", by);
}

/// <summary>
/// Lets one operation run at a time (Mutual exclusion): the start, a mod change or a server button. Whatever comes
/// meanwhile is refused and not queued. Checking and beginning are one step.
/// </summary>
internal sealed class OperationGate(IHostApplicationLifetime lifetime, TimeProvider time)
{
    private readonly Lock _lock = new();
    private Operation? _current;
    private Task _task = Task.CompletedTask;
    private bool _closing;
    private volatile string? _lastError;
    private (string? Name, DateTimeOffset Until) _by;

    private static readonly TimeSpan Remembered = TimeSpan.FromSeconds(10);

    public Operation? Current
    {
        get { lock (_lock) return _current; }
    }

    /// <summary>Who or what is at work, or was a moment ago. Null if nobody is known.</summary>
    public string? By
    {
        get { lock (_lock) return _current is not null ? _current.By : time.GetUtcNow() < _by.Until ? _by.Name : null; }
    }

    /// <summary>What went wrong last with the start or a change, or null.</summary>
    public string? LastError { get => _lastError; set => _lastError = value; }

    /// <summary>
    /// Begins an operation, or throws a <see cref="RefusedException"/>. It runs on its own, also when the request
    /// ends, and gets the token that says the manager is closing.
    /// </summary>
    /// <param name="check">Throws if the operation must not begin. Nothing else can begin or end meanwhile.</param>
    /// <param name="work">For changes: must report its own errors, because nobody waits for the task.</param>
    public Task Begin(Operation operation, Action check, Func<CancellationToken, Task> work)
    {
        lock (_lock)
        {
            if (_closing) throw RefusedException.Conflict("The manager is closing.");
            if (_current is { } other) throw RefusedException.Conflict(other.Refusal);
            check();
            _current = operation;
            return _task = Task.Run(async () =>
            {
                try
                {
                    await work(lifetime.ApplicationStopping);
                }
                finally
                {
                    lock (_lock) (_current, _by) = (null, (operation.By, time.GetUtcNow() + Remembered));
                }
            });
        }
    }

    /// <summary>Refuses new operations from now on, cancels the running one and waits for its end.</summary>
    public async Task CloseAsync(CancellationToken ct)
    {
        Task running;
        lock (_lock)
        {
            _closing = true;
            running = _task;
        }
        lifetime.StopApplication(); // Cancels the token the operations have.
        await running.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
