using System;
using System.Collections.Generic;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using Net4x.Runtime.Remoting.Internal;
using Net4x.Runtime.Remoting.Internal.Serialization;
using Xunit;

namespace Net4x.Runtime.Remoting.Tests
{
    public class SerializerTests
    {
        private static RemotingBinaryFormatter Formatter(TypeFilterLevel level = TypeFilterLevel.Full)
            => new(ObjRefMarshaller.Instance) { FilterLevel = level };

        private static T RoundTrip<T>(T value)
        {
            var f = Formatter();
            var bytes = f.SerializeToArray(value);
            return (T)f.DeserializeFromArray(bytes, 0, bytes.Length);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(true)]
        [InlineData((byte)7)]
        [InlineData('x')]
        [InlineData(-12345)]
        [InlineData(3.25d)]
        [InlineData("hello")]
        public void Primitives_round_trip(object value) => Assert.Equal(value, RoundTrip(value));

        [Fact]
        public void Decimal_datetime_guid_timespan_round_trip()
        {
            Assert.Equal(12.345m, RoundTrip(12.345m));
            var dt = new DateTime(2026, 7, 29, 13, 45, 12, DateTimeKind.Utc);
            var back = RoundTrip(dt);
            Assert.Equal(dt, back);
            Assert.Equal(dt.Kind, back.Kind);
            Assert.Equal(TimeSpan.FromMinutes(90), RoundTrip(TimeSpan.FromMinutes(90)));
            var g = Guid.NewGuid();
            Assert.Equal(g, RoundTrip(g));
        }

        [Fact]
        public void Serializable_dto_round_trips_including_private_fields()
        {
            var order = new Order { Id = 5, Customer = "ACME", Total = 9.99m, Placed = DateTime.UtcNow };
            order.Lines.Add("a");
            order.SetSecret("classified");
            order.NotSent = "must-not-travel";

            var back = RoundTrip(order);

            Assert.Equal(5, back.Id);
            Assert.Equal("ACME", back.Customer);
            Assert.Equal(9.99m, back.Total);
            Assert.Equal(new[] { "a" }, back.Lines);
            Assert.Equal("classified", back.RevealSecret());
            Assert.Null(back.NotSent);          // [NonSerialized] is honoured
        }

        [Fact]
        public void Cycles_and_shared_references_are_preserved()
        {
            var a = new Node { Name = "a" };
            var b = new Node { Name = "b" };
            a.Next = b;
            b.Next = a;          // cycle
            a.Self = a;          // self reference

            var back = RoundTrip(a);

            Assert.Equal("a", back.Name);
            Assert.Equal("b", back.Next.Name);
            Assert.Same(back, back.Next.Next);
            Assert.Same(back, back.Self);
        }

        [Fact]
        public void Shared_reference_stays_shared()
        {
            var shared = new Order { Id = 1 };
            var list = new List<Order> { shared, shared };
            var back = RoundTrip(list);
            Assert.Same(back[0], back[1]);
        }

        [Fact]
        public void ISerializable_uses_its_constructor()
        {
            var back = RoundTrip(new CustomSerializable { A = 7, B = "seven" });
            Assert.Equal(7, back.A);
            Assert.Equal("seven", back.B);
        }

        [Fact]
        public void Deserialization_callbacks_fire()
        {
            var back = RoundTrip(new WithCallbacks { Value = 3 });
            Assert.Equal(3, back.Value);
            Assert.True(back.OnDeserializedRan);
            Assert.True(back.OnDeserializationRan);
        }

        [Fact]
        public void Shadowed_fields_do_not_collide()
        {
            var d = new DerivedDto();
            d.Set(11, 22);
            var back = RoundTrip(d);
            Assert.Equal(11, back.GetBase());
            Assert.Equal(22, back.GetDerived());
        }

        [Fact]
        public void Arrays_of_every_shape_round_trip()
        {
            Assert.Equal(new[] { 1, 2, 3 }, RoundTrip(new[] { 1, 2, 3 }));
            Assert.Equal(new byte[] { 1, 2, 250 }, RoundTrip(new byte[] { 1, 2, 250 }));
            Assert.Equal(new[] { "a", null, "c" }, RoundTrip(new[] { "a", null, "c" }));

            var jagged = new[] { new[] { 1, 2 }, new[] { 3 } };
            var backJagged = RoundTrip(jagged);
            Assert.Equal(2, backJagged.Length);
            Assert.Equal(new[] { 3 }, backJagged[1]);

            var multi = new int[2, 3];
            multi[0, 0] = 1; multi[1, 2] = 6;
            var backMulti = RoundTrip(multi);
            Assert.Equal(1, backMulti[0, 0]);
            Assert.Equal(6, backMulti[1, 2]);
            Assert.Equal(2, backMulti.GetLength(0));
            Assert.Equal(3, backMulti.GetLength(1));
        }

        [Fact]
        public void Enums_round_trip_with_their_type()
        {
            var back = RoundTrip(Priority.High);
            Assert.Equal(Priority.High, back);
            Assert.IsType<Priority>(back);
        }

        [Fact]
        public void Boxed_object_array_preserves_runtime_types()
        {
            var values = new object[] { 1, "two", 3.0, Priority.Low, null, Guid.Empty };
            var back = RoundTrip(values);
            Assert.Equal(1, back[0]);
            Assert.Equal("two", back[1]);
            Assert.Equal(3.0, back[2]);
            Assert.Equal(Priority.Low, back[3]);
            Assert.Null(back[4]);
            Assert.Equal(Guid.Empty, back[5]);
        }

        [Fact]
        public void Exceptions_round_trip_with_their_type_and_data()
        {
            var back = RoundTrip(new CustomFailure("boom", 42));
            Assert.Equal("boom", back.Message);
            Assert.Equal(42, back.Code);
        }

        [Fact]
        public void Non_serializable_type_fails_with_a_useful_message()
        {
            var ex = Assert.Throws<System.Runtime.Serialization.SerializationException>(
                () => RoundTrip(new NotSerializable()));
            Assert.Contains("NotSerializable", ex.Message);
            Assert.Contains("[Serializable]", ex.Message);
        }

        [Fact]
        public void TypeFilterLevel_Low_blocks_unregistered_application_types()
        {
            var f = Formatter();                                   // Full to write
            var bytes = f.SerializeToArray(new Order { Id = 1 });

            var reader = Formatter(TypeFilterLevel.Low);
            var ex = Assert.Throws<System.Runtime.Serialization.SerializationException>(
                () => reader.DeserializeFromArray(bytes, 0, bytes.Length));
            Assert.Contains("TypeFilterLevel.Low", ex.Message);
        }

        [Fact]
        public void TypeFilterLevel_Low_allows_an_explicitly_registered_assembly()
        {
            RemotingConfiguration.AllowAssembly(typeof(Order).Assembly);
            var f = Formatter();
            var bytes = f.SerializeToArray(new Order { Id = 3 });

            var reader = Formatter(TypeFilterLevel.Low);
            var back = (Order)reader.DeserializeFromArray(bytes, 0, bytes.Length);
            Assert.Equal(3, back.Id);
        }

        private class NotSerializable { public int X { get; set; } }
    }
}
