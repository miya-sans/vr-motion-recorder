using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using VRMR.App.ViewModels;
using VRMR.App.Views;
using VRMR.Render;

namespace VRMR.App.Viewport
{
    sealed class ViewportBenchmark(MainWindow window, ShellViewModel shell)
    {
        const int FramesPerBatch = 16;
        static readonly TimeSpan Warmup = TimeSpan.FromSeconds(1.5);
        readonly TimeSpan _duration = TimeSpan.FromSeconds(shell.Host.Options.BenchmarkSeconds);
        readonly Process _process = Process.GetCurrentProcess();
        readonly int _uiThread = OperatingSystem.IsWindows() ? GetCurrentThreadId() : 0;
        readonly GpuView _view = window.RenderViewport;

        public async Task RunAsync(CancellationToken cancellation)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("The uncapped viewport benchmark requires ANGLE on Windows.");
            using var process = _process;
            var host = shell.Host;
            var takes = shell.Takes;
            var stats = _view.Stats;
            if (host.Options.BenchmarkLive)
            {
                takes.ShowMesh = true;
                takes.ShowDevices = true;
                takes.ShowHeadset = true;
                takes.ShowPlayArea = true;
                takes.ShowBaseStations = true;
                await WaitForAsync(() => host.Live.HasLiveMotion,
                    "No live motion arrived. Check that the live sources are working.", cancellation);
                takes.Present();
                if (_view.PendingSceneMesh is { } liveMesh) await liveMesh.WaitAsync(cancellation);
                _view.RedrawOnSubmit = false;
                using var liveViewport = OpenOffscreen();
                await MeasureThroughputAsync(liveViewport, "Live preview", cancellation);
                return;
            }

            takes.ShowMesh = true;
            takes.ShowSkeleton = false;
            takes.ShowDevices = false;
            takes.ShowHeadset = false;
            takes.ShowPlayArea = false;
            takes.ShowBaseStations = false;
            if (!await host.Session.OpenAsync(host.Options.BenchmarkTake).WaitAsync(cancellation))
                throw new InvalidOperationException("The benchmark take could not be opened.");
            if (!await host.Session.WhenSolved().WaitAsync(cancellation) || host.Session.Clip?.Profile == null)
                throw new InvalidOperationException("The benchmark take needs a solved avatar. " + host.Session.SolveError);

            takes.SeekStartCommand.Execute(null);
            if (_view.PendingSceneMesh is { } mesh)
                await mesh.WaitAsync(cancellation);
            await WaitForAsync(() => stats.Triangles > 0,
                "The benchmark avatar mesh did not draw. Check the avatar model and GPU view.", cancellation);

            await MeasureIdleAsync(cancellation);
            _view.RedrawOnSubmit = false;
            takes.Loop = true;
            host.Clock.Speed = 1;
            takes.TogglePlayCommand.Execute(null);
            if (!host.Clock.Playing)
                throw new InvalidOperationException("The benchmark take has no playable segment.");
            using var viewport = OpenOffscreen();
            await MeasureThroughputAsync(viewport, "Playing, mesh", cancellation, requireMesh: true);
            takes.ShowSkeleton = true;
            takes.ShowMesh = false;
            await MeasureThroughputAsync(viewport, "Playing, skeleton only", cancellation);

            takes.ShowSkeleton = false;
            takes.ShowMesh = true;
            takes.ShowDevices = true;
            takes.ShowHeadset = true;
            takes.ShowPlayArea = true;
            takes.ShowBaseStations = true;
            host.TakePresenter.BenchmarkDevices = new SimulatedBenchmarkDevices(Clock.Now);
            try
            {
                takes.Present();
                await MeasureThroughputAsync(viewport, "Playing, mesh and 14 simulated devices", cancellation,
                    requireMesh: true);
            }
            finally { host.TakePresenter.BenchmarkDevices = null; }
        }

        OffscreenViewport OpenOffscreen()
        {
            var viewport = new OffscreenViewport
            {
                Scaling = (float)window.RenderScaling,
                Msaa = _view.Msaa,
                Theme = _view.ViewTheme
            };
            var camera = _view.Camera;
            viewport.Camera.LookFrom(camera.Yaw, camera.Pitch);
            viewport.Camera.Orthographic = camera.Orthographic;
            viewport.Camera.Distance = camera.Distance;
            viewport.Camera.Fov = camera.Fov;
            viewport.Camera.Target = camera.Target;
            return viewport;
        }

        async Task MeasureThroughputAsync(OffscreenViewport viewport, string name, CancellationToken cancellation,
            bool requireMesh = false)
        {
            shell.Takes.Present();
            viewport.ShowMesh = _view.ShowMesh;
            viewport.ShowSkeleton = _view.ShowSkeleton;
            viewport.ShowDevices = _view.ShowDevices;
            viewport.ShowHeadset = _view.ShowHeadset;
            viewport.ShowPlayArea = _view.ShowPlayArea;
            viewport.ShowBaseStations = _view.ShowBaseStations;
            int width = Math.Max(1, (int)(_view.Bounds.Width * viewport.Scaling)),
                height = Math.Max(1, (int)(_view.Bounds.Height * viewport.Scaling));
            long previousFrame = Stopwatch.GetTimestamp();
            Func<ViewFrame> nextFrame = AdvanceFrame;
            await RunBatchesAsync(Warmup, false);
            if (requireMesh && viewport.Triangles == 0)
                throw new InvalidOperationException("The offscreen benchmark drew no avatar mesh during " + name + ".");

            AppLog.Info(FormattableString.Invariant(
                $"Benchmark {name} at {width}x{height} px, uncapped offscreen, MSAA {viewport.Msaa}, {viewport.Triangles} triangles, GPU {viewport.Adapter}, GL {viewport.GlVersion}"));
            var (frames, elapsed, allocated) = await RunBatchesAsync(_duration, true);
            AppLog.Info(FormattableString.Invariant(
                $"Benchmark {name}: {frames / elapsed.TotalSeconds:0.0} FPS ({frames} GPU-completed frames in {elapsed.TotalSeconds:0.00} s), {elapsed.TotalMilliseconds / frames:0.00} ms/frame, {allocated / (double)frames:0.0} B allocated/frame on the benchmark thread"));

            ViewFrame AdvanceFrame()
            {
                long now = Stopwatch.GetTimestamp();
                shell.Takes.OnFrameTick(Stopwatch.GetElapsedTime(previousFrame, now));
                previousFrame = now;
                return _view.Frame;
            }

            async Task<(long frames, TimeSpan elapsed, long allocated)> RunBatchesAsync(TimeSpan duration,
                bool measureAllocations)
            {
                long frames = 0, allocated = 0;
                var elapsed = TimeSpan.Zero;
                do
                {
                    cancellation.ThrowIfCancellationRequested();
                    long bytes = measureAllocations ? GC.GetAllocatedBytesForCurrentThread() : 0;
                    long start = Stopwatch.GetTimestamp();
                    viewport.RenderBatch(width, height, FramesPerBatch, nextFrame);
                    elapsed += Stopwatch.GetElapsedTime(start);
                    if (measureAllocations) allocated += GC.GetAllocatedBytesForCurrentThread() - bytes;
                    frames += FramesPerBatch;
                    await Dispatcher.Yield(DispatcherPriority.Background);
                } while (elapsed < duration);
                cancellation.ThrowIfCancellationRequested();
                return (frames, elapsed, allocated);
            }
        }

        async Task MeasureIdleAsync(CancellationToken cancellation)
        {
            var stats = _view.Stats;
            await Task.Delay(Warmup, cancellation);

            _process.Refresh();
            TimeSpan processStart = _process.TotalProcessorTime, uiStart = UiThreadCpu();
            long framesStart = stats.FramesDrawn, timelineStart = window.TimelineView.FramesDrawn;
            long allocatedStart = GC.GetTotalAllocatedBytes(), start = Stopwatch.GetTimestamp();
            await Task.Delay(_duration, cancellation);

            double wall = Stopwatch.GetElapsedTime(start).TotalSeconds;
            long allocated = GC.GetTotalAllocatedBytes() - allocatedStart;
            long frames = stats.FramesDrawn - framesStart;
            long timeline = window.TimelineView.FramesDrawn - timelineStart;
            _process.Refresh();
            double cores = (_process.TotalProcessorTime - processStart).TotalSeconds / wall;
            string uiCpu = _uiThread == 0
                ? "n/a"
                : FormattableString.Invariant($"{(UiThreadCpu() - uiStart).TotalSeconds / wall:P1}");
            AppLog.Info(FormattableString.Invariant(
                $"Benchmark Paused, mesh (desktop idle): {frames} viewport redraws and {timeline} timeline redraws in {wall:0.00} s, process {cores:0.000} CPU cores, UI thread {uiCpu}, process allocations {allocated / wall / 1024:0.0} KiB/s"));
        }

        static async Task WaitForAsync(Func<bool> ready, string error, CancellationToken cancellation)
        {
            long start = Stopwatch.GetTimestamp();
            while (!ready())
            {
                if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(15))
                    throw new InvalidOperationException(error);
                await Task.Delay(100, cancellation);
            }
        }

        TimeSpan UiThreadCpu()
        {
            if (_uiThread == 0) return TimeSpan.Zero;
            foreach (ProcessThread thread in _process.Threads)
            {
                using (thread)
                    if (thread.Id == _uiThread) return thread.TotalProcessorTime;
            }

            return TimeSpan.Zero;
        }

        [DllImport("kernel32.dll")]
        static extern int GetCurrentThreadId();
    }
}
