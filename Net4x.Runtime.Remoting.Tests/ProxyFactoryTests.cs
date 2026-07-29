using System;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Proxies;
using Net4x.Runtime.Remoting.Internal.Emit;
using Xunit;

namespace Net4x.Runtime.Remoting.Tests
{
    public class ProxyFactoryTests
    {
        private sealed class RecordingInterceptor : IRemotingInterceptor
        {
            public System.Reflection.MethodBase LastMethod;
            public object[] LastArgs;
            public object Result;
            public Action<object[]> Mutate;

            public object Invoke(System.Reflection.MethodBase method, object[] args)
            {
                LastMethod = method;
                LastArgs = args;
                Mutate?.Invoke(args);
                return Result;
            }
        }

        private static readonly ObjRef DummyRef =
            new("tcp://localhost:1/x", new RemotingTypeInfo(typeof(object)), new ChannelInfo(Array.Empty<object>()));

        private static T Create<T>(RecordingInterceptor interceptor)
            => (T)ProxyFactory.CreateProxy(typeof(T), interceptor, DummyRef);

        [Fact]
        public void Interface_proxy_intercepts_and_marks_itself_as_a_proxy()
        {
            var interceptor = new RecordingInterceptor { Result = 7 };
            var proxy = Create<IOrderService>(interceptor);

            Assert.True(RemotingServices.IsTransparentProxy(proxy));
            Assert.Equal(7, proxy.Add(3, 4));
            Assert.Equal("Add", interceptor.LastMethod.Name);
            Assert.Equal(new object[] { 3, 4 }, interceptor.LastArgs);
        }

        [Fact]
        public void Virtual_class_members_are_intercepted()
        {
            var interceptor = new RecordingInterceptor { Result = 99 };
            var proxy = Create<VirtualService>(interceptor);

            Assert.Equal(99, proxy.Double(5));      // not 10 — the call went to the interceptor
            Assert.Equal("Double", interceptor.LastMethod.Name);
        }

        /// <summary>
        /// The headline safety property. Confirmed in spike 0.2: a subclass proxy silently runs
        /// non-virtual members locally, so the factory must refuse to build one at all.
        /// </summary>
        [Fact]
        public void Non_virtual_members_are_rejected_loudly()
        {
            var ex = Assert.Throws<RemotingProxyException>(
                () => Create<NonVirtualService>(new RecordingInterceptor()));

            Assert.Contains("Double", ex.Message);
            Assert.Contains("LOCALLY", ex.Message);
            Assert.Contains("virtual", ex.Message);
            Assert.DoesNotContain("Triple", ex.Message);   // the virtual one is fine
        }

        [Fact]
        public void Non_virtual_members_can_be_opted_out_of_explicitly()
        {
            var interceptor = new RecordingInterceptor { Result = 30 };
            var proxy = Create<OptedOutService>(interceptor);

            Assert.Equal(30, proxy.Remoted(10));       // intercepted
            Assert.Equal(20, proxy.LocalOnly(10));     // ran locally, as the attribute permits
        }

        [Fact]
        public void Ref_and_out_parameters_are_copied_back()
        {
            var interceptor = new RecordingInterceptor
            {
                Result = true,
                Mutate = args => args[1] = new Order { Id = 77 },
            };
            var proxy = Create<IOrderService>(interceptor);

            Assert.True(proxy.TryLookup(1, out var order));
            Assert.Equal(77, order.Id);
        }

        [Fact]
        public void Ref_value_types_are_copied_back()
        {
            var interceptor = new RecordingInterceptor { Mutate = args => args[0] = 15 };
            var proxy = Create<IOrderService>(interceptor);

            var total = 5;
            proxy.Accumulate(ref total, 10);
            Assert.Equal(15, total);
        }

        [Fact]
        public void Generic_methods_are_intercepted_with_closed_type_arguments()
        {
            var interceptor = new RecordingInterceptor { Result = "echoed" };
            var proxy = Create<IOrderService>(interceptor);

            Assert.Equal("echoed", proxy.Echo("input"));
            var method = (System.Reflection.MethodInfo)interceptor.LastMethod;
            Assert.True(method.IsGenericMethod);
        }

        [Fact]
        public void Properties_are_intercepted_through_their_accessors()
        {
            var interceptor = new RecordingInterceptor { Result = "remote-name" };
            var proxy = Create<IOrderService>(interceptor);

            Assert.Equal("remote-name", proxy.Name);
            Assert.Equal("get_Name", interceptor.LastMethod.Name);

            proxy.Name = "assigned";
            Assert.Equal("set_Name", interceptor.LastMethod.Name);
            Assert.Equal("assigned", interceptor.LastArgs[0]);
        }

        [Fact]
        public void Void_methods_work()
        {
            var interceptor = new RecordingInterceptor();
            var proxy = Create<IOrderService>(interceptor);
            proxy.Ping();
            Assert.Equal("Ping", interceptor.LastMethod.Name);
        }

        [Fact]
        public void Proxy_types_are_cached_per_contract()
        {
            var a = Create<IOrderService>(new RecordingInterceptor());
            var b = Create<IOrderService>(new RecordingInterceptor());
            Assert.Same(a.GetType(), b.GetType());
        }

        /// <summary>
        /// An implicit interface implementation is virtual-FINAL. Checking IsVirtual alone would let it
        /// through and it would then run locally with no warning.
        /// </summary>
        [Fact]
        public void Sealed_interface_implementations_are_treated_as_non_interceptable()
        {
            var offending = typeof(SealedImplService).GetMethod(nameof(SealedImplService.Compute));
            Assert.True(offending.IsVirtual);       // looks interceptable...
            Assert.True(offending.IsFinal);         // ...but is not overridable

            // Opted out, so the proxy builds; the class-typed call runs locally.
            var proxy = Create<SealedImplService>(new RecordingInterceptor { Result = 999 });
            Assert.Equal(10, proxy.Compute(5));
        }

        /// <summary>
        /// The interface slot is ours to fill even when the class implementation is sealed, so a call
        /// through an interface-typed reference IS intercepted.
        /// </summary>
        [Fact]
        public void Interface_slots_are_reimplemented_even_when_the_class_member_is_sealed()
        {
            var interceptor = new RecordingInterceptor { Result = 999 };
            var proxy = Create<SealedImplService>(interceptor);

            Assert.Equal(10, ((SealedImplService)proxy).Compute(5));   // local
            Assert.Equal(999, ((IThing)proxy).Compute(5));             // remoted
            Assert.Equal("Compute", interceptor.LastMethod.Name);
            Assert.Equal(typeof(IThing), interceptor.LastMethod.DeclaringType);
        }

        /// <summary>
        /// A member that CAN be overridden but cannot be remoted gets an emitted guard rather than a
        /// silent local call or a failure at first use on the far side.
        /// </summary>
        [Fact]
        public void Unremotable_signatures_get_a_throwing_guard()
        {
            var proxy = Create<IUnremotable>(new RecordingInterceptor { Result = 5 });

            var onReturn = Assert.Throws<InvalidOperationException>(() => proxy.GetBad());
            Assert.Contains("return type", onReturn.Message);
            Assert.Contains("Unmarshalable", onReturn.Message);

            var onParam = Assert.Throws<InvalidOperationException>(() => proxy.TakeBad(new Unmarshalable()));
            Assert.Contains("parameter", onParam.Message);
            Assert.Contains("Unmarshalable", onParam.Message);

            Assert.Equal(5, proxy.Fine(1));      // the remotable member on the same contract still works
        }

        [Fact]
        public void Non_public_contract_is_rejected_with_a_clear_message()
        {
            var ex = Assert.Throws<RemotingProxyException>(
                () => ProxyFactory.CreateProxy(typeof(InternalService), new RecordingInterceptor(), DummyRef));
            Assert.Contains("not public", ex.Message);
        }

        internal class InternalService : MarshalByRefObject
        {
            public virtual int X() => 1;
        }
    }
}
