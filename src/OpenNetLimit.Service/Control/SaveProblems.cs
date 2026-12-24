using System.Text.Json;
using System.Text.Json.Nodes;
using OpenNetLimit.Core.IPC;

namespace OpenNetLimit.Service.Control;

/// <summary>
/// What the service couldn't write, each until a later write of the same file works. The status
/// carries the newest. The reply to a change carries the one that change ran into, since the
/// change is in force and only a restart shows that it's gone.
/// </summary>
public sealed class SaveProblems
{
    private readonly object _lock = new();

    /// <summary>Oldest first, one for each source.</summary>
    private readonly List<(string Source, ServiceProblem Problem)> _open = [];

    private readonly AsyncLocal<Request?> _request = new();

    /// <summary>
    /// The newest one still open, or null. One about a change goes before the service's own work:
    /// on a full disk that fails every few seconds, and would hide the change a restart loses.
    /// </summary>
    public ServiceProblem? Newest
    {
        get
        {
            lock (_lock)
            {
                return _open.FindLast(open => open.Problem.Kind == ServiceProblemKinds.Change).Problem
                    ?? _open.LastOrDefault().Problem;
            }
        }
    }

    /// <summary>A write failed. <paramref name="source"/> names what was written, as <see cref="Saved"/> does.</summary>
    public void Failed(string source, ServiceProblem problem)
    {
        lock (_lock)
        {
            _open.RemoveAll(open => open.Source == source);
            _open.Add((source, problem));
            if (problem.Kind == ServiceProblemKinds.Change)
                _request.Value?.Sources.Add(source);
        }
    }

    /// <summary>A write worked. Each one writes the whole file, so what failed before is in it too.</summary>
    public void Saved(string source)
    {
        lock (_lock)
            _open.RemoveAll(open => open.Source == source);
    }

    /// <summary>
    /// Starts noting which changes the caller's request couldn't save. The saves run inside the
    /// handlers, on the request's own flow, so another client's failure isn't taken for this one's.
    /// </summary>
    internal Request Track() => _request.Value = new Request(this);

    internal sealed class Request(SaveProblems problems)
    {
        public HashSet<string> Sources { get; } = [];

        /// <summary>
        /// The reply, with why the change couldn't be saved when that's so. A request can save one
        /// file more than once, and only how the last save went counts.
        /// </summary>
        public string AddTo(string reply, JsonSerializerOptions options)
        {
            ServiceProblem? problem;
            lock (problems._lock)
                problem = problems._open.FindLast(open => Sources.Contains(open.Source)).Problem;
            if (problem is null || JsonNode.Parse(reply) is not JsonObject body)
                return reply;
            body[ServiceProblem.NotSavedField] = JsonSerializer.SerializeToNode(problem, options);
            return body.ToJsonString(options);
        }
    }
}
