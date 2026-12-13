#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Glome;

// Optional scoped wall times. Capture on the calling thread, including RD callbacks
// when the render server runs on its own thread. A survey owns a single capture.
internal sealed class FrameTrace : IDisposable
{
    internal readonly record struct Span(string Name, long Start, long End, int Thread);
    private static volatile FrameTrace? _active;
    internal readonly List<Span> Spans = new(8192);
    internal readonly int MainThread = Environment.CurrentManagedThreadId;
    public FrameTrace() => _active = this;
    public void Dispose() => _active = null;

    internal readonly struct Scope : IDisposable
    {
        private readonly FrameTrace? _owner;
        private readonly string _name;
        private readonly long _start;
        internal Scope(FrameTrace? owner, string name)
        {
            _owner = owner;
            _name = name;
            _start = owner == null ? 0 : Stopwatch.GetTimestamp();
        }
        public void Dispose()
        {
            if (_owner == null) return;
            var span = new Span(_name, _start, Stopwatch.GetTimestamp(), Environment.CurrentManagedThreadId);
            lock (_owner.Spans) _owner.Spans.Add(span);
        }
    }
    internal static Scope Time(string callback) => new(_active, callback);
    internal static Scope Builder(object builder) => _active is { } owner ? new(owner, builder.GetType().Name) : default;
}
