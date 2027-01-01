namespace Castle.Facilities.AutoTx.Tests
{
    using Castle.MicroKernel.Registration;
    using Castle.Services.Transaction;
    using Castle.Windsor;
    using NUnit.Framework;

    [TestFixture]
    public class AsyncTransactionTests
    {
        private WindsorContainer _container = null!;
        private ITransactionManager _manager = null!;
        private Service _service = null!;

        [SetUp]
        public void SetUp()
        {
            _container = new WindsorContainer();
            _container.AddFacility<AutoTxFacility>();
            _container.Register(Component.For<ITransactionManager>().ImplementedBy<DefaultTransactionManager>(),
                                Component.For<Service>(),
                                Component.For<IReader>().ImplementedBy<Reader>());
            _manager = _container.Resolve<ITransactionManager>();
            _service = _container.Resolve<Service>();
        }

        [TearDown]
        public void TearDown() => _container.Dispose();

        [Transactional]
        public class Service
        {
            [Transaction]
            public virtual Task Run(Func<Task> body) => body();

            [Transaction]
            public virtual Task<int> Get(Func<Task<int>> body) => body();

            [Transaction]
            public virtual int Sync(Func<int> body) => body();

#if NETFRAMEWORK
            [Transaction(IsDistributed = true)]
            public virtual Task Ambient(Func<Task> body) => body();
#endif
        }

        public interface IReader
        {
            Task<T> Read<T>(Func<Task<T>> body);
        }

        [Transactional]
        public class Reader : IReader
        {
            [Transaction]
            public Task<T> Read<T>(Func<Task<T>> body) => body();
        }

        private sealed class Resource : IResource, IDisposable
        {
            public List<string> Calls { get; } = new();
            public bool FailCommit { get; set; }
            public void Start() => Calls.Add("start");
            public void Commit()
            {
                Calls.Add("commit");
                if (FailCommit) throw new InvalidOperationException();
            }
            public void Rollback() => Calls.Add("rollback");
            public void Dispose() => Calls.Add("dispose");
        }

        public enum Outcome { Success, Fault, Cancellation }

        [Test]
        public async Task OriginalFaultsSurviveCompletion([Values] bool generic, [Values] bool delayed)
        {
            var resource = new Resource();
            var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var faults = new Exception[] { new OperationCanceledException(), new InvalidOperationException() };
            if (!delayed) source.SetException(faults);

            Task<int> Work()
            {
                _manager.CurrentTransaction!.Enlist(resource);
                return source.Task;
            }

            Task result = generic ? _service.Get(Work) : _service.Run(Work);
            if (delayed) source.SetException(faults);

            try
            {
                await result;
                Assert.Fail("The target faulted.");
            }
            catch (OperationCanceledException ex)
            {
                Assert.That(ex, Is.SameAs(faults[0]));
            }

            Assert.That(result.IsFaulted, Is.True);
            Assert.That(result.Exception!.InnerExceptions, Is.EqualTo(faults));
            Assert.That(resource.Calls, Is.EqualTo(new[] { "start", "rollback", "dispose" }));
        }

        [Test]
        public async Task TransactionFollowsReturnedTask([Values] bool generic, [Values] bool delayed, [Values] Outcome outcome)
        {
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resource = new Resource();
            var error = new InvalidOperationException();
            var token = new CancellationToken(true);
            ITransaction? before = null;
            ITransaction? after = null;
            async Task<int> Work()
            {
                before = _manager.CurrentTransaction!;
                before.Enlist(resource);
                if (delayed)
                {
                    await gate.Task.ConfigureAwait(false);
                }
                after = _manager.CurrentTransaction;
                if (outcome == Outcome.Fault) throw error;
                if (outcome == Outcome.Cancellation) token.ThrowIfCancellationRequested();
                return 42;
            }

            // Reading CurrentTransaction first initializes the caller's activity.
            Assert.That(_manager.CurrentTransaction, Is.Null);
            Task result = generic ? _service.Get(Work) : _service.Run(Work);
            var pendingCalls = resource.Calls.ToArray();
            var caller = _manager.CurrentTransaction;
            gate.SetResult(0);
            try
            {
                await result;
                Assert.That(outcome, Is.EqualTo(Outcome.Success));
                if (generic) Assert.That(await (Task<int>) result, Is.EqualTo(42));
            }
            catch (OperationCanceledException ex) when (outcome == Outcome.Cancellation)
            {
                Assert.That(result.IsCanceled, Is.True);
                Assert.That(ex.CancellationToken, Is.EqualTo(token));
            }
            catch (InvalidOperationException ex) when (outcome == Outcome.Fault)
            {
                Assert.That(ex, Is.SameAs(error));
            }

            if (delayed) Assert.That(pendingCalls, Is.EqualTo(new[] { "start" }));
            Assert.That(caller, Is.Null);
            Assert.That(after, Is.SameAs(before));
            Assert.That(resource.Calls, Is.EqualTo(new[] { "start", outcome == Outcome.Success ? "commit" : "rollback", "dispose" }));
            Assert.That(_manager.CurrentTransaction, Is.Null);
        }

        [Test]
        public async Task RequiredChildRestoresParentAndForcesRollbackEvenWhenCaught()
        {
            var resource = new Resource();
            await _service.Run(async () =>
            {
                var parent = _manager.CurrentTransaction!;
                parent.Enlist(resource);
                var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var child = _service.Get(async () =>
                {
                    var current = _manager.CurrentTransaction!;
                    await gate.Task.ConfigureAwait(false);
                    Assert.That(current.IsChildTransaction, Is.True);
                    Assert.That(_manager.CurrentTransaction, Is.SameAs(current));
                    throw new InvalidOperationException();
                });
                var caller = _manager.CurrentTransaction;
                gate.SetResult(0);
                try { await child; Assert.Fail("Expected child failure."); }
                catch (InvalidOperationException) { }
                Assert.That(caller, Is.SameAs(parent));
                Assert.That(_manager.CurrentTransaction, Is.SameAs(parent));
                Assert.That(parent.IsRollbackOnlySet, Is.True);
                Assert.That(resource.Calls, Is.EqualTo(new[] { "start" }));
            });
            Assert.That(resource.Calls, Is.EqualTo(new[] { "start", "rollback", "dispose" }));
        }

        [Test]
        public async Task IndependentPendingCallsCanFinishInEitherOrder()
        {
            Assert.That(_manager.CurrentTransaction, Is.Null);
            var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var a = new Resource();
            var b = new Resource();
            var one = _service.Run(() => { _manager.CurrentTransaction!.Enlist(a); return first.Task; });
            var two = _service.Run(() => { _manager.CurrentTransaction!.Enlist(b); return second.Task; });
            first.SetResult(1);
            try { await one; Assert.That(b.Calls, Is.EqualTo(new[] { "start" })); }
            finally { second.SetResult(2); await two; }
            Assert.That(a.Calls, Is.EqualTo(new[] { "start", "commit", "dispose" }));
            Assert.That(b.Calls, Is.EqualTo(a.Calls));
        }

        [Test]
        public async Task RequiredInCapturedContextStartsFreshAfterOwnerExits([Values] bool rollback)
        {
            var resume = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resource = new Resource();
            Task? worker = null;
            _service.Sync(() =>
            {
                if (rollback) _manager.CurrentTransaction!.SetRollbackOnly();
                worker = Task.Run(async () =>
                {
                    await resume.Task;
                    Assert.That(_manager.CurrentTransaction, Is.Null);
                    _service.Sync(() =>
                    {
                        var current = _manager.CurrentTransaction!;
                        Assert.That(current.IsChildTransaction, Is.False);
                        current.Enlist(resource);
                        return 0;
                    });
                    Assert.That(_manager.CurrentTransaction, Is.Null);
                });
                return 0;
            });
            resume.SetResult(0);
            await worker!;
            Assert.That(resource.Calls, Is.EqualTo(new[] { "start", "commit", "dispose" }));
        }

        [Test]
        public async Task CapturedContextFallsBackToTheStillActiveParentAfterChildExits()
        {
            var resource = new Resource();
            await _service.Run(async () =>
            {
                var parent = _manager.CurrentTransaction;
                var resume = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task? worker = null;
                _service.Sync(() =>
                {
                    worker = Task.Run(async () =>
                    {
                        await resume.Task;
                        Assert.That(_manager.CurrentTransaction, Is.SameAs(parent));
                        _manager.CurrentTransaction!.Enlist(resource);
                    });
                    return 0;
                });
                resume.SetResult(0);
                await worker!;
                Assert.That(resource.Calls, Is.EqualTo(new[] { "start" }));
            });
            Assert.That(resource.Calls, Is.EqualTo(new[] { "start", "commit", "dispose" }));
        }

        [Test]
        public async Task ParallelSynchronousWorkersCommitIndependentlyAfterInitialTransaction()
        {
            _service.Sync(() => 0);
            var a = new Resource();
            var b = new Resource();
            var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var finish = new ManualResetEventSlim();
            var first = Task.Run(() => _service.Sync(() =>
            {
                var transaction = _manager.CurrentTransaction!;
                transaction.Enlist(a);
                started.SetResult(0);
                Assert.That(finish.Wait(TimeSpan.FromSeconds(15)), Is.True);
                transaction.SetRollbackOnly();
                return 0;
            }));
            try
            {
                await Task.WhenAny(started.Task, first);
                await Task.Run(() => _service.Sync(() =>
                {
                    _manager.CurrentTransaction!.Enlist(b);
                    return 0;
                }));
                Assert.That(b.Calls, Is.EqualTo(new[] { "start", "commit", "dispose" }));
            }
            finally
            {
                finish.Set();
                await first;
            }
            Assert.That(a.Calls, Is.EqualTo(new[] { "start", "rollback", "dispose" }));
            Assert.That(_manager.CurrentTransaction, Is.Null);
        }

        [Test]
        public async Task FailedCommitFaultsTheResultAndDisposesTheResource()
        {
            var resource = new Resource { FailCommit = true };
            var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = _container.Resolve<IReader>().Read(() =>
            {
                _manager.CurrentTransaction!.Enlist(resource);
                return gate.Task;
            });
            gate.SetResult("value");
            try
            {
                await result;
                Assert.Fail("A failed commit must not return a result.");
            }
            catch (CommitResourceException ex)
            {
                Assert.That(ex.InnerException, Is.TypeOf<InvalidOperationException>());
            }
            Assert.That(resource.Calls, Is.EqualTo(new[] { "start", "commit", "dispose" }));
            Assert.That(_manager.CurrentTransaction, Is.Null);
        }

        [Test]
        public async Task ExplicitRollbackOnlyAfterAwaitPreservesResult()
        {
            var resource = new Resource();
            var value = await _container.Resolve<IReader>().Read(async () =>
            {
                _manager.CurrentTransaction!.Enlist(resource);
                await Task.Yield();
                _manager.CurrentTransaction!.SetRollbackOnly();
                return "value";
            });
            Assert.That(value, Is.EqualTo("value"));
            Assert.That(resource.Calls, Is.EqualTo(new[] { "start", "rollback", "dispose" }));
        }

#if NETFRAMEWORK
        [Test]
        public async Task AmbientScopeFlowsAcrossAwaitAndDoesNotLeakToCaller()
        {
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var original = System.Transactions.Transaction.Current;
            var result = _service.Ambient(async () =>
            {
                var ambient = System.Transactions.Transaction.Current;
                await gate.Task.ConfigureAwait(false);
                Assert.That(ambient, Is.Not.Null);
                Assert.That(System.Transactions.Transaction.Current, Is.SameAs(ambient));
            });
            var caller = System.Transactions.Transaction.Current;
            gate.SetResult(0);
            await result;
            Assert.That(caller, Is.SameAs(original));
            Assert.That(System.Transactions.Transaction.Current, Is.SameAs(original));
        }
#endif

        [Test]
        public void CaughtTransactionExceptionFromRequiredChildStillPreventsCommit()
        {
            var resource = new Resource();
            var failure = new TransactionException("failed inside the target");
            _service.Sync(() =>
            {
                _manager.CurrentTransaction!.Enlist(resource);
                var actual = Assert.Throws<TransactionException>(() => _service.Sync(() => throw failure));
                Assert.That(actual, Is.SameAs(failure));
                return 1;
            });

            Assert.That(resource.Calls, Is.EqualTo(new[] { "start", "rollback", "dispose" }));
            Assert.That(_manager.CurrentTransaction, Is.Null);
        }

        [Test]
        public void SyncExceptionsStillEscapeDirectly()
        {
            var resource = new Resource();
            Assert.Throws<InvalidOperationException>(() => _service.Sync(() =>
            {
                _manager.CurrentTransaction!.Enlist(resource);
                throw new InvalidOperationException();
            }));
            Assert.That(resource.Calls, Is.EqualTo(new[] { "start", "rollback", "dispose" }));
            Assert.That(_manager.CurrentTransaction, Is.Null);
        }
    }
}
