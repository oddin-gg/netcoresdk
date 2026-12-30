using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

// The fixtures exist to break the walker's rules, so the analyzers that ban the same calls are
// silenced for this file only.
#pragma warning disable RS0030
#pragma warning disable VSTHRD002
#pragma warning disable CS0649
#pragma warning disable SYSLIB1054

namespace Coverlet.Core.Instrumentation.Tracker
{
    internal static class CounterFixture
    {
        internal static void Hit() => Console.WriteLine("hit");
    }
}

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest
{
    internal interface IRestFixture
    {
        void Post();
    }
}

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp
{
    internal interface ITransportFixture
    {
        void Reset();
    }
}

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery
{
    internal sealed class OffendingRest
    {
        internal static void Run(Rest.IRestFixture rest) => rest.Post();
    }

    internal sealed class OffendingTransport
    {
        internal static void Run(Amqp.ITransportFixture transport) => transport.Reset();
    }

    internal sealed class OffendingLock
    {
        private readonly object _gate = new();

        internal void Run()
        {
            lock (_gate)
            {
            }
        }
    }

    internal sealed class OffendingLambda
    {
        internal static Action Make() => () => Console.WriteLine("x");
    }

    internal sealed class OffendingCapturingLambda
    {
        internal static Action Make(string text) => () => Console.WriteLine(text);
    }

    internal sealed class OffendingLocalFunction
    {
        internal static void Run()
        {
            Local();

            static void Local() => Console.WriteLine("x");
        }
    }

    internal sealed class OffendingAsync
    {
        internal static async Task Run()
        {
            await Task.CompletedTask;
        }
    }

    internal sealed class OffendingGenericMethod
    {
        internal static Task<int> Run() => Task.Run(() => 1);
    }

    internal sealed class OffendingResult
    {
        internal static int Read(Task<int> task) => task.Result;
    }

    internal sealed class OffendingWait
    {
        internal static void Wait(Task task) => task.Wait();
    }

    internal sealed class OffendingNow
    {
        internal static DateTimeOffset Now() => DateTimeOffset.Now;

        internal static DateTimeOffset UtcNow() => DateTimeOffset.UtcNow;
    }

    internal sealed class OffendingField
    {
        internal System.IO.Stream? Unused;
    }

    internal sealed class OffendingStaticConstructor
    {
        static OffendingStaticConstructor()
        {
            Console.WriteLine("x");
        }
    }

    internal sealed class OffendingMethodGroup
    {
        internal static Action<object> Enter() => Monitor.Enter;
    }

    internal sealed class OffendingSecondClassRoot
    {
        internal static void Run() => OffendingSecondClass.Help();
    }

    internal sealed class OffendingSecondClass
    {
        internal static void Help() => Console.WriteLine("x");
    }

    internal sealed class OffendingSynchronized
    {
        [MethodImpl(MethodImplOptions.Synchronized)]
        internal static void Locked()
        {
        }
    }

    internal sealed class OffendingInterface : System.Threading.IThreadPoolWorkItem
    {
        void System.Threading.IThreadPoolWorkItem.Execute()
        {
        }
    }

    internal sealed class OffendingBase : System.IO.MemoryStream
    {
    }

    internal sealed class OffendingCast
    {
        internal static object Cast(object value) => (System.IO.Stream)value;
    }

    internal sealed class OffendingToken
    {
        internal static Type Token() => typeof(System.IO.Stream);
    }

    internal sealed class OffendingElementType
    {
        internal TimeProvider[]? Unused;
    }

    internal sealed class OffendingProperty
    {
        internal static System.IO.Stream? Value { get; set; }
    }

    internal sealed class OffendingReturn
    {
        internal static System.IO.Stream? Make() => null;
    }

    internal sealed class OffendingParameter
    {
        internal static void Take(System.IO.Stream? stream)
        {
        }
    }

    internal sealed class OffendingConstraint<T>
        where T : System.IO.Stream
    {
    }

    internal sealed class OffendingMethodConstraint
    {
        internal static void Take<T>()
            where T : System.IO.Stream
        {
        }
    }

    internal sealed class OffendingMemberInfo
    {
        internal static Type? Declaring() => typeof(string).DeclaringType;
    }

    internal sealed class OffendingGenericArgument
    {
        internal static bool Make() => RuntimeHelpers.IsReferenceOrContainsReferences<System.IO.Stream>();
    }

    internal sealed class OffendingTypeSpec
    {
        internal static object Cast(object value) => (List<System.IO.Stream>)value;
    }

    internal sealed class OffendingLocal
    {
        internal static object Unused(bool flag)
        {
            System.IO.Stream? unused = null;
            if (flag)
            {
                unused = System.IO.Stream.Null;
            }

            GC.KeepAlive(unused);
            return unused!;
        }
    }

    internal sealed class OffendingCatch
    {
        internal static void Run()
        {
            try
            {
                Console.WriteLine("x");
            }
            catch (System.IO.IOException ex)
            {
                Console.WriteLine(ex.Message);
            }
        }
    }

    internal sealed class OffendingExternalField
    {
        internal static object Any() => System.Net.IPAddress.Any;
    }

    internal sealed class OffendingVirtualMethodGroup
    {
        internal static Func<string?> Read()
        {
            var reader = new StringReader("x");
            return reader.ReadLine;
        }
    }

    internal sealed class OffendingDateTimeNow
    {
        internal static DateTime Now() => DateTime.Now;

        internal static DateTime UtcNow() => DateTime.UtcNow;

        internal static DateTime Today() => DateTime.Today;
    }

    internal sealed class OffendingEnvironment
    {
        internal static int TickCount() => Environment.TickCount;

        internal static long TickCount64() => Environment.TickCount64;

        internal static string MachineName() => Environment.MachineName;
    }

    internal sealed class OffendingRandomShared
    {
        internal static Random Shared() => Random.Shared;
    }

    internal sealed class OffendingGuidNewGuid
    {
        internal static Guid New() => Guid.NewGuid();

        internal static Guid Version7() => Guid.CreateVersion7();
    }

    internal sealed class OffendingParallelLinq
    {
        internal static int Run() => ParallelEnumerable.Range(0, 100).Count();
    }

    internal sealed class OffendingBlockingCollection
    {
        internal static object Make() => new System.Collections.Concurrent.BlockingCollection<int>();
    }

    internal sealed class OffendingConcurrentDictionary
    {
        internal static object Make() => new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
    }

    internal sealed class OffendingLazy
    {
        internal static int Read(Lazy<int> value) => value.Value;
    }

    internal sealed class OffendingProgress
    {
        internal static object Make() => new Progress<int>();
    }

    internal sealed class OffendingAppDomain
    {
        internal static string Name() => AppDomain.CurrentDomain.FriendlyName;
    }

    internal sealed class OffendingActivator
    {
        internal static object? Make(Type type) => Activator.CreateInstance(type);
    }

    internal static class OffendingNative
    {
        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getpid")]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(
            System.Runtime.InteropServices.DllImportSearchPath.System32)]
        internal static extern int ProcessId();
    }

    internal sealed class OffendingConsole
    {
        internal static void Write() => Console.WriteLine("x");
    }

    internal sealed class OffendingTimeProvider
    {
        internal static DateTimeOffset Now(TimeProvider clock) => clock.GetUtcNow();
    }

    internal sealed class OffendingThread
    {
        internal static Thread Make() => new Thread(() => { });
    }

    internal sealed class OffendingTaskMembers
    {
        internal static Task Delay() => Task.Delay(1);

        internal static TaskAwaiter GetAwaiter(Task task) => task.GetAwaiter();
    }

    internal sealed class OffendingTcsSet
    {
        internal static void Complete(TaskCompletionSource<long?> reply) => reply.SetResult(1);
    }

    internal interface IOffendingDefaultMethod
    {
        void Call() => Console.WriteLine("x");
    }

    internal sealed class OffendingDefaultMethod : IOffendingDefaultMethod
    {
    }

    internal interface IOffendingStaticMethod
    {
        static void Call() => Console.WriteLine("x");
    }

    internal sealed class OffendingStaticInterfaceMethod
    {
        internal static void Run() => IOffendingStaticMethod.Call();
    }

    internal interface IOutput
    {
        void Write();
    }

    internal sealed class ConsoleOutput : IOutput
    {
        public void Write() => Console.WriteLine("x");
    }

    internal sealed class InterfaceUser
    {
        internal static void Run(IOutput output) => output.Write();
    }

    internal sealed class StoppedType
    {
        internal static void Help() => Console.WriteLine("x");
    }

    internal sealed class StopListUser
    {
        internal static void Run() => StoppedType.Help();
    }

    internal sealed class CleanDependency
    {
        private readonly Dictionary<long, List<string>> _byId = new();
        private readonly ImmutableHashSet<long> _seen = ImmutableHashSet.Create<long>();
        private long _value;
        private object? _slot;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal long Run(long id, Random random, DateTimeOffset at, TaskCompletionSource<long?> reply)
        {
            _byId[id] = new List<string> { "a", "b" };
            var count = _byId[id].Count;
            var next = random.NextInt64(10);
            var text = string.Create(
                CultureInfo.InvariantCulture,
                $"{id}:{count}:{next}:{at.ToUnixTimeMilliseconds()}");
            var length = text.Length;
            var compared = Interlocked.CompareExchange(ref _value, length, 0);
            var slot = Interlocked.CompareExchange(ref _slot, new object(), null);
            var seen = Volatile.Read(ref _value);
            var task = reply.Task;
            var done = task.IsCompleted || task.IsFaulted || task.IsCanceled || task.IsCompletedSuccessfully;
            var span = at - TimeSpan.FromMinutes(1);
            var math = Math.Max(seen, compared) + (done ? 1 : 0) + (span > at ? 1 : 0) + (slot is null ? 1 : 0);
            var items = _byId.Values.SelectMany(list => list).Where(s => s.Length > 0).ToList();
            var hash = HashCode.Combine(id, count, next);
            var tuple = (id, done);
            var builder = new StringBuilder();
            builder.Append(text).Append('\n');
            var empty = Array.Empty<long>();
            var immutable = _seen.Add(id);
            Func<long, bool> positive = value => value > 0;
            var ok = positive(id) && immutable.Contains(id) && empty.Length == 0;
            var typeName = typeof(CleanDependency).Name;
            return math + items.Count + hash + tuple.Item1 + builder.Length + typeName.Length +
                   (ok ? 1 : 0);
        }
    }

    internal sealed class OffendingSynchronizedList
    {
        internal static void Run(object item)
            => System.Collections.ArrayList.Synchronized(new System.Collections.ArrayList()).Add(item);
    }

    internal sealed class OffendingAwaiter
    {
        internal static void Run(Action next) => default(YieldAwaitable).GetAwaiter().OnCompleted(next);
    }

    internal sealed class CleanMeasured
    {
        internal static void Run() => Coverlet.Core.Instrumentation.Tracker.CounterFixture.Hit();
    }

    /// <summary>Forms the compiler turns into calls of its own choice.</summary>
    internal sealed class CleanCompilerForms
    {
        internal static IEnumerable<long> Iterator(long last)
        {
            for (var value = 0L; value < last; value++)
            {
                yield return value;
            }
        }

        internal static List<long> ListExpression(long value) => [value, value + 1];

        internal static long[] Spread(long[] first, List<long> second) => [.. first, .. second];

        internal static (long, long, long, long, long, long, long, long) LongTuple() => (1, 2, 3, 4, 5, 6, 7, 8);

        internal static long[] ArrayOfConstants() => new long[] { 1, 2, 3, 4, 5, 6, 7, 8 };

        internal static string ParamsSpan(string value) => string.Join(",", value, value);

        internal static long Unreachable(long value)
            => value > 0 ? value : throw new System.Diagnostics.UnreachableException();
    }
}
