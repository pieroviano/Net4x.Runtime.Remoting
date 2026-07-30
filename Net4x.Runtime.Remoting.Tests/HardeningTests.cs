using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Serialization;
using Net4x.Runtime.Remoting.Internal;
using Net4x.Runtime.Remoting.Internal.Serialization;
using Xunit;

// System.Reflection declares a delegate of the same name.
using TypeFilter = Net4x.Runtime.Remoting.Internal.Serialization.TypeFilter;

namespace Net4x.Runtime.Remoting.Tests
{
    /// <summary>
    /// What the deserializer and the dispatcher do with input designed to hurt them.
    /// </summary>
    /// <remarks>
    /// Every payload here is reachable before authentication: a receiver channel deserializes an
    /// inbound frame before it looks up a uri or checks a filter level, so anything that can open a
    /// socket can send these.
    /// </remarks>
    public class HardeningTests
    {
        private static RemotingBinaryFormatter Formatter(TypeFilterLevel level = TypeFilterLevel.Full)
            => new(ObjRefMarshaller.Instance) { FilterLevel = level };

        // ---------------------------------------------------------------- graph depth

        /// <summary>
        /// The one that used to kill the process outright: recursion is stack depth, and a stack
        /// overflow cannot be caught, so no handler anywhere ran.
        /// </summary>
        [Fact]
        public void A_graph_nested_past_the_limit_is_rejected_rather_than_overflowing_the_stack()
        {
            var payload = NestedArrayPayload(RemotingConfiguration.MaxGraphDepth + 50);

            var ex = Assert.Throws<SerializationException>(
                () => Formatter().DeserializeFromArray(payload, 0, payload.Length));

            Assert.Contains("nests more than", ex.Message);
            Assert.Contains(nameof(RemotingConfiguration.MaxGraphDepth), ex.Message);
        }

        /// <summary>The depth that killed the process before the bound existed.</summary>
        [Fact]
        public void A_deeply_nested_payload_costs_a_rejection_not_the_process()
        {
            var payload = NestedArrayPayload(50_000);

            Assert.Throws<SerializationException>(
                () => Formatter().DeserializeFromArray(payload, 0, payload.Length));
        }

        [Fact]
        public void A_graph_within_the_limit_still_round_trips()
        {
            var payload = NestedArrayPayload(RemotingConfiguration.MaxGraphDepth - 2);

            var result = Formatter().DeserializeFromArray(payload, 0, payload.Length);

            Assert.IsType<object[]>(result);
        }

        /// <summary>
        /// The writer enforces the same bound, so a graph too deep to be read fails on the side that
        /// can still do something about it rather than at the far end.
        /// </summary>
        [Fact]
        public void The_writer_refuses_a_graph_the_reader_would_reject()
        {
            object nested = "leaf";
            for (var i = 0; i < RemotingConfiguration.MaxGraphDepth + 10; i++)
                nested = new[] { nested };

            var ex = Assert.Throws<SerializationException>(() => Formatter().SerializeToArray(nested));

            Assert.Contains(nameof(RemotingConfiguration.MaxGraphDepth), ex.Message);
        }

        [Fact]
        public void MaxGraphDepth_rejects_a_meaningless_value()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => RemotingConfiguration.MaxGraphDepth = 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => RemotingConfiguration.MaxGraphDepth = -1);
        }

        // ---------------------------------------------------------------- declared sizes

        /// <summary>
        /// Ten bytes used to buy a hundred megabytes of allocation, because the reader believed a
        /// length it had no way to honour.
        /// </summary>
        [Fact]
        public void A_byte_array_longer_than_the_payload_is_rejected()
        {
            var payload = Header().Concat(new[] { Tag.ByteArray }).Concat(VarInt(100_000_000)).ToArray();

            var ex = Assert.Throws<SerializationException>(
                () => Formatter().DeserializeFromArray(payload, 0, payload.Length));

            Assert.Contains("100000000", ex.Message);
            Assert.Contains("remain", ex.Message);
        }

        [Fact]
        public void An_array_declaring_more_elements_than_the_payload_holds_is_rejected()
        {
            var payload = Header()
                .Concat(new[] { Tag.Array })
                .Concat(NewTypeRef(typeof(object)))
                .Concat(new byte[] { 1 })          // rank
                .Concat(VarInt(int.MaxValue))      // length
                .Concat(VarInt(0))                 // lower bound
                .ToArray();

            Assert.Throws<SerializationException>(
                () => Formatter().DeserializeFromArray(payload, 0, payload.Length));
        }

        [Theory]
        [InlineData(0)]      // no such array
        [InlineData(64)]     // past the CLR's own limit of 32
        public void An_array_of_impossible_rank_is_rejected(byte rank)
        {
            var payload = Header()
                .Concat(new[] { Tag.Array })
                .Concat(NewTypeRef(typeof(object)))
                .Concat(new[] { rank })
                .ToArray();

            var ex = Assert.Throws<SerializationException>(
                () => Formatter().DeserializeFromArray(payload, 0, payload.Length));

            Assert.Contains("rank", ex.Message);
        }

        /// <summary>
        /// Many dimensions, each individually plausible: it is the product that gets allocated, and
        /// multiplying them can overflow back into a number that passes a naive check.
        /// </summary>
        [Fact]
        public void An_array_whose_dimensions_multiply_out_of_range_is_rejected()
        {
            var payload = Header()
                .Concat(new[] { Tag.Array })
                .Concat(NewTypeRef(typeof(object)))
                .Concat(new byte[] { 8 })          // rank
                .ToArray()
                .ToList();

            for (var d = 0; d < 8; d++)
            {
                payload.AddRange(VarInt(100_000));   // length
                payload.AddRange(VarInt(0));         // lower bound
            }

            var bytes = payload.ToArray();
            Assert.Throws<SerializationException>(
                () => Formatter().DeserializeFromArray(bytes, 0, bytes.Length));
        }

        [Fact]
        public void An_ordinary_array_is_unaffected_by_the_bound()
        {
            var f = Formatter();
            var bytes = f.SerializeToArray(new[] { 1, 2, 3, 4, 5 });

            Assert.Equal(new[] { 1, 2, 3, 4, 5 }, (int[])f.DeserializeFromArray(bytes, 0, bytes.Length));
        }

        // ---------------------------------------------------------------- deny list

        /// <summary>
        /// The deny list names the type that makes a gadget work; a subclass is the same gadget. The
        /// entry for the abstract <see cref="FileSystemInfo"/> used to block nothing at all, because
        /// only its subclasses can be constructed and they carry different names.
        /// </summary>
        [Theory]
        [InlineData(typeof(FileSystemInfo))]
        [InlineData(typeof(FileInfo))]
        [InlineData(typeof(DirectoryInfo))]
        [InlineData(typeof(System.Diagnostics.Process))]
        public void Denied_types_and_their_subclasses_are_blocked_at_every_filter_level(Type denied)
        {
            foreach (var level in new[] { TypeFilterLevel.Low, TypeFilterLevel.Full })
            {
                var ex = Assert.Throws<SerializationException>(() => TypeFilter.Validate(denied, level));
                Assert.Contains("code-execution vector", ex.Message);
            }
        }

        [Fact]
        public void Ordinary_types_are_still_allowed()
        {
            TypeFilter.Validate(typeof(Order), TypeFilterLevel.Full);
            TypeFilter.Validate(typeof(int), TypeFilterLevel.Low);
            TypeFilter.Validate(typeof(string), TypeFilterLevel.Low);
        }

        // ---------------------------------------------------------------- method resolution

        /// <summary>
        /// A received message names a method and a parameter list, and nothing downstream re-checks
        /// that the member belonged to the published contract — so the search must not consider
        /// members the contract never exposed.
        /// </summary>
        [Theory]
        [InlineData(nameof(Surface.PublicMethod), true)]
        [InlineData("PrivateMethod", false)]
        [InlineData("StaticMethod", false)]
        [InlineData("ProtectedMethod", false)]
        public void Only_the_public_instance_surface_is_reachable_from_a_wire_message(string method, bool reachable)
        {
            var target = new Surface();
            var call = WireCall(typeof(Surface), method);

            if (reachable)
            {
                Assert.Equal("public", RemotingServices.ExecuteMessage(target, call).ReturnValue);
                return;
            }

            var reply = RemotingServices.ExecuteMessage(target, call);
            Assert.NotNull(reply.Exception);
            Assert.Contains(method, reply.Exception.Message);
        }

        /// <summary>An explicit interface implementation is private, but must stay callable.</summary>
        [Fact]
        public void An_explicitly_implemented_interface_method_is_still_reachable()
        {
            var target = new Surface();
            var call = WireCall(typeof(IHidden), nameof(IHidden.Hidden));

            Assert.Equal("hidden", RemotingServices.ExecuteMessage(target, call).ReturnValue);
        }

        /// <summary>
        /// A non-public interface cannot be a remoting contract — `ProxyFactory` refuses to proxy one —
        /// so reaching its members through the interface fallback would expose something no client
        /// could legitimately have called.
        /// </summary>
        [Fact]
        public void A_method_on_an_internal_interface_is_not_reachable()
        {
            var target = new Surface();
            var call = WireCall(typeof(IInternalMaintenance), nameof(IInternalMaintenance.Wipe));

            var reply = RemotingServices.ExecuteMessage(target, call);

            Assert.NotNull(reply.Exception);
            Assert.Contains(nameof(IInternalMaintenance), reply.Exception.Message);
            Assert.Contains("not public", reply.Exception.Message);
        }

        // ---------------------------------------------------------------- delegates

        /// <summary>
        /// The delegate record is the one exception to "delegates are denied", so it carries its own
        /// limit. A static delegate is rebuilt from a method the *sender* named, and anything that
        /// invokes it while the graph is still being built calls whatever they picked.
        /// </summary>
        [Fact]
        public void A_static_delegate_is_refused_below_Full()
        {
            var payload = Formatter().SerializeToArray(new Action(StaticTarget));

            var ex = Assert.Throws<SerializationException>(
                () => Formatter(TypeFilterLevel.Low).DeserializeFromArray(payload, 0, payload.Length));

            Assert.Contains("static method", ex.Message);
            Assert.Contains("TypeFilterLevel", ex.Message);
        }

        /// <summary>Full is the trusted level a child application domain runs at; DoCallBack needs this.</summary>
        [Fact]
        public void A_static_delegate_still_round_trips_at_Full()
        {
            var payload = Formatter().SerializeToArray(new Action(StaticTarget));

            var back = Formatter(TypeFilterLevel.Full).DeserializeFromArray(payload, 0, payload.Length);

            Assert.IsType<Action>(back);
        }

        private static void StaticTarget() { }

        // ---------------------------------------------------------------- frame size

        [Fact]
        public void MaxFrameLength_is_reachable_and_validated()
        {
            var original = RemotingConfiguration.MaxFrameLength;
            try
            {
                RemotingConfiguration.MaxFrameLength = 1024;
                Assert.Equal(1024, RemotingConfiguration.MaxFrameLength);

                Assert.Throws<ArgumentOutOfRangeException>(() => RemotingConfiguration.MaxFrameLength = 0);
                Assert.Throws<ArgumentOutOfRangeException>(() => RemotingConfiguration.MaxFrameLength = -1);
            }
            finally
            {
                RemotingConfiguration.MaxFrameLength = original;
            }
        }

        // ---------------------------------------------------------------- stream bounds

        /// <summary>
        /// The size bounds are measured against the bytes remaining, which only a seekable stream can
        /// report. A stream that cannot must be buffered rather than silently losing the bound.
        /// </summary>
        [Fact]
        public void A_hostile_payload_is_rejected_even_on_a_non_seekable_stream()
        {
            var payload = Header().Concat(new[] { Tag.ByteArray }).Concat(VarInt(100_000_000)).ToArray();

            using var forwardOnly = new ForwardOnlyStream(payload);
            Assert.Throws<SerializationException>(() => Formatter().Deserialize(forwardOnly));
        }

        /// <summary>A stream that only goes forwards — what a NetworkStream is.</summary>
        private sealed class ForwardOnlyStream : Stream
        {
            private readonly MemoryStream _inner;
            public ForwardOnlyStream(byte[] bytes) => _inner = new MemoryStream(bytes);

            public override bool CanSeek => false;
            public override bool CanRead => true;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        // ---------------------------------------------------------------- proxy cache

        /// <summary>
        /// The periodic sweep only fires after a few hundred additions, so nothing else reaches it.
        /// It removes by comparing the entry it read, which is a different dictionary operation from
        /// the removal everything else does.
        /// </summary>
        [Fact]
        public void The_proxy_cache_survives_a_sweep()
        {
            var kept = new List<object>();
            for (var i = 0; i < 600; i++)
            {
                var url = $"tcp://sweep-{i}.invalid:9/obj";
                kept.Add(IdentityTable.GetOrAddProxy(url, () => new object()));
            }

            // Reference identity still holds for everything that is still alive.
            for (var i = 0; i < 600; i++)
            {
                var url = $"tcp://sweep-{i}.invalid:9/obj";
                Assert.Same(kept[i], IdentityTable.GetOrAddProxy(url, () => new object()));
            }
        }

        // ---------------------------------------------------------------- helpers

        public interface IHidden
        {
            string Hidden();
        }

        internal interface IInternalMaintenance
        {
            string Wipe();
        }

        public class Surface : MarshalByRefObject, IHidden, IInternalMaintenance
        {
            public virtual string PublicMethod() => "public";
            private string PrivateMethod() => "private";
            protected string ProtectedMethod() => "protected";
            public static string StaticMethod() => "static";
            string IHidden.Hidden() => "hidden";
            string IInternalMaintenance.Wipe() => "wiped";
        }

        /// <summary>Builds the form a MethodCall arrives in: names only, no MethodBase.</summary>
        private static IMethodCallMessage WireCall(Type declaringType, string methodName)
        {
            var info = new SerializationInfo(typeof(MethodCall), new FormatterConverter());
            info.AddValue("__Uri", "test/uri");
            info.AddValue("__MethodName", methodName);
            info.AddValue("__TypeName", TypeNameHelper.GetAssemblyQualifiedName(declaringType));
            info.AddValue("__MethodSignature", Array.Empty<string>(), typeof(string[]));
            info.AddValue("__GenericArguments", null, typeof(string[]));
            info.AddValue("__Args", Array.Empty<object>(), typeof(object[]));
            info.AddValue("__CallContext", new LogicalCallContext(), typeof(LogicalCallContext));

            var ctor = typeof(MethodCall).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(SerializationInfo), typeof(StreamingContext) }, null);

            return (IMethodCallMessage)ctor.Invoke(
                new object[] { info, new StreamingContext(StreamingContextStates.Remoting) });
        }

        private static byte[] Header()
        {
            var header = new List<byte>();
            header.AddRange(BitConverter.GetBytes(StreamHeader.Magic));
            header.Add(StreamHeader.Version);
            return header.ToArray();
        }

        private static byte[] VarInt(int value)
        {
            var bytes = new List<byte>();
            var v = unchecked((uint)value);
            while (v >= 0x80) { bytes.Add((byte)(v | 0x80)); v >>= 7; }
            bytes.Add((byte)v);
            return bytes.ToArray();
        }

        /// <summary>A type reference in its "new type follows" form, as the writer emits it.</summary>
        private static byte[] NewTypeRef(Type type)
        {
            var name = TypeNameHelper.GetAssemblyQualifiedName(type);
            var bytes = new List<byte> { 0 };                 // varint 0 = a name follows
            bytes.AddRange(VarInt(name.Length));              // BinaryWriter's 7-bit length prefix
            bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(name));
            return bytes.ToArray();
        }

        /// <summary><paramref name="levels"/> nested single-element object arrays around a null.</summary>
        private static byte[] NestedArrayPayload(int levels)
        {
            var bytes = new List<byte>(Header());
            for (var i = 0; i < levels; i++)
            {
                bytes.Add(Tag.Array);
                if (i == 0) bytes.AddRange(NewTypeRef(typeof(object)));
                else bytes.AddRange(VarInt(1));               // back-reference to type id 0
                bytes.Add(1);                                 // rank
                bytes.AddRange(VarInt(1));                    // length
                bytes.AddRange(VarInt(0));                    // lower bound
            }
            bytes.Add(Tag.Null);
            return bytes.ToArray();
        }
    }
}
