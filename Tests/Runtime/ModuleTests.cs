using NUnit.Framework;

namespace KFramework.Tests
{
    [TestFixture]
    public class ModuleTests
    {
        private sealed class DummyModule : TModule<DummyModule> { }

        [Test]
        public void NullableInstance_WhenGameCoreNotBootstrapped_ReturnsNull()
        {
            Assume.That(KGameCore.Instance, Is.Null);

            Assert.DoesNotThrow(() =>
            {
                Assert.IsNull(DummyModule.NullableInstance);
                Assert.IsNull(KGameCore.GetSystem<DummyModule>());
            });
        }
    }
}
