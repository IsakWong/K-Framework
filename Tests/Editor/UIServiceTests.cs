using System.Threading;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;

namespace KFramework.Tests
{
    [TestFixture]
    public class UIServiceTests
    {
        private sealed class CloseGate : UIAnimation
        {
            public readonly UniTaskCompletionSource Finished = new();
            public int CloseCount { get; private set; }

            public override UniTask PlayOpenAsync(CanvasGroup canvasGroup, CancellationToken ct = default)
                => UniTask.CompletedTask;

            public override UniTask PlayCloseAsync(CanvasGroup canvasGroup, CancellationToken ct = default)
            {
                CloseCount++;
                return Finished.Task;
            }
        }

        private UIService _service;
        private GameObject _canvas;

        [SetUp]
        public void SetUp()
        {
            var host = new GameObject(nameof(UIServiceTests));
            host.SetActive(false);
            _service = host.AddComponent<UIService>();
            _canvas = _service.HudRoot.root.gameObject;
        }

        [TearDown]
        public void TearDown()
        {
            if (_canvas != null) Object.DestroyImmediate(_canvas);
            if (_service != null) Object.DestroyImmediate(_service.gameObject);
        }

        private UIPanel OpenWindow(UIAnimation animation)
        {
            var window = new GameObject("测试窗口", typeof(RectTransform));
            window.transform.SetParent(_canvas.transform, false);
            var panel = window.AddComponent<UIPanel>();
            panel.Layer = UILayer.Window;
            panel.PanelAnimation = animation;
            _service.PushAsync(panel).GetAwaiter().GetResult();
            return panel;
        }

        [Test]
        public void CloseAsync_VisibleWindow_WaitsForAnimationBeforeDeactivationAndReuse()
        {
            var gate = new CloseGate();
            var panel = OpenWindow(gate);
            var closing = _service.CloseAsync(panel);

            Assert.AreEqual(1, gate.CloseCount);
            Assert.AreEqual(UniTaskStatus.Pending, closing.Status);
            Assert.IsFalse(_service.IsOpen(panel));
            Assert.IsTrue(panel.gameObject.activeSelf);

            gate.Finished.TrySetResult();
            closing.GetAwaiter().GetResult();
            Assert.IsFalse(panel.gameObject.activeSelf);

            _service.PushAsync(panel).GetAwaiter().GetResult();
            Assert.IsTrue(_service.IsOpen(panel));
            _service.CloseAsync(panel).GetAwaiter().GetResult();
            Assert.AreEqual(2, gate.CloseCount);
        }

        [Test]
        public void CloseAsync_SuspendedWindow_DoesNotPlayCloseTwice()
        {
            var gate = new CloseGate();
            gate.Finished.TrySetResult();
            var panel = OpenWindow(gate);
            var top = OpenWindow(new UIAnimationNone());
            Assert.AreEqual(1, gate.CloseCount);

            _service.CloseAsync(panel).GetAwaiter().GetResult();
            Assert.AreEqual(1, gate.CloseCount);
            Assert.IsTrue(_service.IsOpen(top));
        }
    }
}
