using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceLocations;
using Object = UnityEngine.Object;
#if UNITY_WEBGL && !UNITY_EDITOR
using Cysharp.Threading.Tasks;
using UnityEngine.ResourceManagement;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.ResourceManagement.Util;
using Stopwatch = System.Diagnostics.Stopwatch;
#endif

namespace KFramework
{
/// <summary>
/// 资源服务：阶段批量加载 + 按路径读取。
///
/// 游戏资源挂在配置上以直接引用存在，随所属 bundle 的依赖一起加载，
/// 运行期不经过本服务；这里只负责「把某个阶段的资源拉进内存」和
/// 「配置 / UI 这类按路径读取的框架资产」。
/// </summary>
public class AssetService : KSingleton<AssetService>, IAssetService
{
    /// <summary>路径 → 资产。</summary>
    private readonly Dictionary<string, Object> _byPath = new();

    /// <summary>已完成的批次：label → 资产列表。</summary>
    private readonly Dictionary<string, IList<Object>> _labelAssets = new();

    /// <summary>批次持有的句柄，ReleaseLabel 时统一释放。</summary>
    private readonly Dictionary<string, List<AsyncOperationHandle>> _labelHandles = new();

    /// <summary>进行中的批次，并发调用共用同一次加载。</summary>
    private readonly Dictionary<string, LabelLoad> _labelLoading = new();

    private sealed class LabelLoad
    {
        public readonly TaskCompletionSource<bool> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Released;
    }

    protected override void OnServiceInit()
    {
        ServiceLocator.Register<IAssetService>(this);
    }

    #region 阶段加载

    public bool IsLabelLoaded(string label)
        => !string.IsNullOrEmpty(label) && _labelHandles.ContainsKey(label);

    public async Task<IList<T>> LoadAssetsAsync<T>(string label, Action<int, int> onProgress = null) where T : Object
    {
        if (string.IsNullOrEmpty(label))
        {
            Debug.LogWarning("[AssetService] 批次 label 为空");
            return Array.Empty<T>();
        }

        if (!_labelAssets.ContainsKey(label))
        {
            if (!_labelLoading.TryGetValue(label, out var pending))
            {
                pending = new LabelLoad();
                _labelLoading.Add(label, pending);
                _ = LoadPendingLabelAsync(label, pending, onProgress);
            }

            await pending.Completion.Task;
            if (pending.Released) return Array.Empty<T>();
        }

        return _labelAssets.TryGetValue(label, out var loaded) ? CastList<T>(loaded) : Array.Empty<T>();
    }

    private async Task LoadPendingLabelAsync(string label, LabelLoad pending, Action<int, int> onProgress)
    {
        try
        {
            await LoadLabelAsync(label, pending, onProgress);
            pending.Completion.SetResult(true);
        }
        catch (Exception e)
        {
            pending.Completion.SetException(e);
        }
        finally
        {
            if (_labelLoading.TryGetValue(label, out var current) && current == pending)
                _labelLoading.Remove(label);
        }
    }

    private async Task LoadLabelAsync(string label, LabelLoad pending, Action<int, int> onProgress)
    {
#if UNITY_EDITOR
        // Editor 下游戏资源是直接引用，随配置天然可用，无需真正加载。
        await Task.Yield();
        if (pending.Released) return;
        onProgress?.Invoke(1, 1);
        if (pending.Released) return;
        _labelAssets[label] = Array.Empty<Object>();
        _labelHandles[label] = new List<AsyncOperationHandle>();
        return;
#else
        var locationHandle = Addressables.LoadResourceLocationsAsync(label, typeof(Object));
        IList<IResourceLocation> locations;
        try
        {
            locations = await locationHandle.Task;
        }
        catch (Exception e)
        {
            Debug.LogError($"[AssetService] 批次 '{label}' 找不到资源: {e.Message}");
            if (locationHandle.IsValid()) Addressables.Release(locationHandle);
            return;
        }

        if (pending.Released)
        {
            if (locationHandle.IsValid()) Addressables.Release(locationHandle);
            return;
        }

        if (locations == null || locations.Count == 0)
        {
            Debug.LogWarning($"[AssetService] 批次 '{label}' 为空（label 是否已挂到条目上？）");
            if (locationHandle.IsValid()) Addressables.Release(locationHandle);
            _labelAssets[label] = Array.Empty<Object>();
            _labelHandles[label] = new List<AsyncOperationHandle>();
            return;
        }

        var handleLocations = new List<IResourceLocation>(locations.Count);
        for (int i = 0; i < locations.Count; i++)
        {
            // 场景由 SceneManager 管理，不能当普通资产加载。
            if (locations[i].ResourceType == typeof(UnityEngine.SceneManagement.Scene))
                continue;

            handleLocations.Add(locations[i]);
        }

        int total = handleLocations.Count;
        Debug.Log($"[AssetService] 批次 '{label}': {total} 个地址");

        if (total == 0)
        {
            _labelAssets[label] = Array.Empty<Object>();
            _labelHandles[label] = new List<AsyncOperationHandle>();
            Addressables.Release(locationHandle);
            return;
        }

        var handles = new List<AsyncOperationHandle>();
        bool keepHandles = false;
        try
        {
#if UNITY_WEBGL
            var loaded = await LoadWebGLLocationsAsync(label, handleLocations, handles, pending, onProgress);
#else
            var loaded = await LoadLocationsAsync(label, handleLocations, handles, pending, onProgress);
#endif
            if (pending.Released) return;

            var results = new List<Object>(total);
            for (int i = 0; i < total; i++)
            {
                var asset = loaded != null && i < loaded.Count ? loaded[i] : null;
                if (asset == null)
                {
                    Debug.LogWarning($"[AssetService] 批次 '{label}' 中资源加载失败: {handleLocations[i].PrimaryKey}");
                    continue;
                }

                results.Add(asset);
                if (handleLocations[i].PrimaryKey is string primaryKey)
                    _byPath[primaryKey] = asset;
            }

            _labelAssets[label] = results;
            _labelHandles[label] = handles;
            keepHandles = true;
        }
        finally
        {
            if (!keepHandles) ReleaseHandles(handles);
            if (locationHandle.IsValid()) Addressables.Release(locationHandle);
        }
#endif
    }

#if !UNITY_EDITOR
    private static async Task<IList<Object>> LoadLocationsAsync(string label, IList<IResourceLocation> locations,
        List<AsyncOperationHandle> handles, LabelLoad pending, Action<int, int> onProgress)
    {
        // 单个资源失败时保留其余资源，失败位保留为 null。
        var handle = Addressables.LoadAssetsAsync<Object>(locations, null, false);
        handles.Add(handle);

        // Addressables 的组进度会遍历子操作，仅在调用方需要进度时读取。
        while (!handle.IsDone)
        {
            if (pending.Released) return null;
            onProgress?.Invoke(Mathf.RoundToInt(handle.PercentComplete * locations.Count), locations.Count);
            await Task.Yield();
        }
        if (pending.Released) return null;
        onProgress?.Invoke(locations.Count, locations.Count);

        if (handle.Status != AsyncOperationStatus.Succeeded)
            Debug.LogWarning($"[AssetService] 批次 '{label}' 有资源加载失败（共 {locations.Count} 个地址）");

        return handle.Result;
    }
#endif

#if UNITY_WEBGL && !UNITY_EDITOR
    private const int WebGLAssetReadBudgetMilliseconds = 4;

    private static async Task<IList<Object>> LoadWebGLLocationsAsync(string label, IList<IResourceLocation> locations,
        List<AsyncOperationHandle> handles, LabelLoad pending, Action<int, int> onProgress)
    {
        var manager = Addressables.ResourceManager;
        var dependenciesByLocation = new IList<IResourceLocation>[locations.Count];
        var bundleHandles = new Dictionary<IResourceLocation, AsyncOperationHandle<IAssetBundleResource>>();

        // 下载仍交给 Addressables。每个 Bundle 只请求一次，由批次持有其句柄。
        for (int i = 0; i < locations.Count; i++)
        {
            var location = locations[i];
            if (manager.GetResourceProvider(typeof(Object), location)?.GetType() != typeof(BundledAssetProvider))
                continue;

            var dependencies = location.Dependencies;
            if (dependencies == null || dependencies.Count == 0 || !SupportsDirectBundleRead(manager, dependencies))
                continue;

            dependenciesByLocation[i] = dependencies;
            foreach (var dependency in dependencies)
            {
                if (bundleHandles.ContainsKey(dependency)) continue;
                var handle = manager.ProvideResource<IAssetBundleResource>(dependency);
                handles.Add(handle);
                bundleHandles.Add(dependency, handle);
            }
        }

        var openedBundles = new Dictionary<IResourceLocation, AssetBundle>();
        onProgress?.Invoke(0, locations.Count);
        foreach (var pair in bundleHandles)
        {
            if (pending.Released) return null;
            var handle = pair.Value;
            while (!handle.IsDone)
            {
                await UniTask.NextFrame();
                if (pending.Released) return null;
            }

            if (handle.IsValid() && handle.Status == AsyncOperationStatus.Succeeded
                && handle.Result?.GetAssetBundle() is AssetBundle bundle
                && bundle != null)
                openedBundles.Add(pair.Key, bundle);
        }

        var results = new Object[locations.Count];
        var fallbackLocations = new List<IResourceLocation>();
        var fallbackIndices = new List<int>();
        var slice = Stopwatch.StartNew();
        for (int i = 0; i < locations.Count; i++)
        {
            if (pending.Released) return null;
            var dependencies = dependenciesByLocation[i];
            if (dependencies != null && HaveAllBundles(openedBundles, dependencies))
                results[i] = ReadBundleAsset(manager, openedBundles[dependencies[0]], locations[i]);

            if (results[i] == null)
            {
                fallbackLocations.Add(locations[i]);
                fallbackIndices.Add(i);
            }

            if (slice.ElapsedMilliseconds < WebGLAssetReadBudgetMilliseconds) continue;
            onProgress?.Invoke(i + 1 - fallbackLocations.Count, locations.Count);
            await UniTask.NextFrame();
            slice.Restart();
        }

        if (pending.Released) return null;
        int directCount = locations.Count - fallbackLocations.Count;
        if (fallbackLocations.Count == 0)
        {
            onProgress?.Invoke(directCount, locations.Count);
            return results;
        }

        Action<int, int> fallbackProgress = onProgress == null ? null :
            (completed, _) => onProgress(directCount + completed, locations.Count);
        var fallback = await LoadLocationsAsync(label, fallbackLocations, handles, pending, fallbackProgress);
        for (int i = 0; fallback != null && i < fallback.Count && i < fallbackIndices.Count; i++)
            results[fallbackIndices[i]] = fallback[i];
        return results;
    }

    private static bool SupportsDirectBundleRead(ResourceManager manager, IList<IResourceLocation> dependencies)
    {
        // 已设置整包预加载时，让原 provider 保留该包的额外加载行为。
        if (dependencies[0].Data is AssetBundleRequestOptions options
            && options.AssetLoadMode != AssetLoadMode.RequestedAssetAndDependencies)
            return false;

        foreach (var dependency in dependencies)
            if (manager.GetResourceProvider(typeof(IAssetBundleResource), dependency)?.GetType() != typeof(AssetBundleProvider))
                return false;
        return true;
    }

    private static bool HaveAllBundles(Dictionary<IResourceLocation, AssetBundle> openedBundles,
        IList<IResourceLocation> dependencies)
    {
        foreach (var dependency in dependencies)
            if (!openedBundles.ContainsKey(dependency)) return false;
        return true;
    }

    private static Object ReadBundleAsset(ResourceManager manager, AssetBundle bundle, IResourceLocation location)
    {
        try
        {
            var path = manager.TransformInternalId(location);
            if (!ResourceManagerConfig.ExtractKeyAndSubKey(path, out var mainPath, out var subKey))
                return bundle.LoadAsset(path, typeof(Object));

            foreach (var asset in bundle.LoadAssetWithSubAssets(mainPath, typeof(Object)))
                if (asset != null && asset.name == subKey) return asset;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[AssetService] WebGL 读取 {location.PrimaryKey} 失败，改用异步加载: {e.Message}");
        }

        return null;
    }
#endif

    private static void ReleaseHandles(List<AsyncOperationHandle> handles)
    {
        for (int i = handles.Count - 1; i >= 0; i--)
            if (handles[i].IsValid()) Addressables.Release(handles[i]);
    }

    public void ReleaseLabel(string label)
    {
        if (string.IsNullOrEmpty(label)) return;

        if (_labelLoading.TryGetValue(label, out var pending))
        {
            pending.Released = true;
            _labelLoading.Remove(label);
        }

        if (_labelHandles.TryGetValue(label, out var handles))
        {
            ReleaseHandles(handles);
            _labelHandles.Remove(label);
        }

        if (_labelAssets.TryGetValue(label, out var assets))
        {
            var keysToRemove = new List<string>();
            foreach (var pair in _byPath)
                foreach (var asset in assets)
                    if (ReferenceEquals(pair.Value, asset))
                    {
                        keysToRemove.Add(pair.Key);
                        break;
                    }

            foreach (var key in keysToRemove) _byPath.Remove(key);
            _labelAssets.Remove(label);
        }
    }

    private static IList<T> CastList<T>(IList<Object> source) where T : Object
    {
        var result = new List<T>(source.Count);
        foreach (var asset in source)
            if (asset is T typed) result.Add(typed);
        return result;
    }

    #endregion

    #region 路径读取

    public async Task<T> LoadAsync<T>(string path) where T : Object
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_byPath.TryGetValue(path, out var cached)) return cached as T;

#if UNITY_EDITOR
        await Task.Yield();
        var editorAsset = UnityEditor.AssetDatabase.LoadAssetAtPath<T>(path);
        if (editorAsset != null) _byPath[path] = editorAsset;
        return editorAsset;
#else
        var handle = Addressables.LoadAssetAsync<T>(path);
        await handle.Task;
        if (handle.Status != AsyncOperationStatus.Succeeded || handle.Result == null)
        {
            Debug.LogError($"[AssetService] 路径加载失败: {path} ({handle.Status})");
            if (handle.IsValid()) Addressables.Release(handle);
            return null;
        }

        _byPath[path] = handle.Result;
        return handle.Result;
#endif
    }

    public T Load<T>(string path) where T : Object
    {
        if (string.IsNullOrEmpty(path))
            throw new InvalidOperationException("[AssetService] 路径为空");

        if (_byPath.TryGetValue(path, out var asset) && asset is T typed)
            return typed;

#if UNITY_EDITOR
        // Editor 下配置 / UI 允许即时读取；游戏资源走直接引用，不受影响。
        var editorAsset = UnityEditor.AssetDatabase.LoadAssetAtPath<T>(path);
        if (editorAsset != null)
        {
            _byPath[path] = editorAsset;
            return editorAsset;
        }
#endif

        throw new InvalidOperationException(
            $"[AssetService] 资源未预热: {path}。请把它所在的分组加入对应阶段的 label。");
    }

    public bool TryLoad<T>(string path, out T value) where T : Object
    {
        value = null;
        if (string.IsNullOrEmpty(path)) return false;

        if (_byPath.TryGetValue(path, out var asset) && asset is T typed)
        {
            value = typed;
            return true;
        }

#if UNITY_EDITOR
        value = UnityEditor.AssetDatabase.LoadAssetAtPath<T>(path);
        if (value == null) return false;
        _byPath[path] = value;
        return true;
#else
        return false;
#endif
    }

    #endregion

    #region 释放

    public void ReleaseAll()
    {
        foreach (var pending in _labelLoading.Values)
            pending.Released = true;
        _labelLoading.Clear();

        foreach (var handles in _labelHandles.Values)
            ReleaseHandles(handles);

        _labelHandles.Clear();
        _labelAssets.Clear();
        _byPath.Clear();
    }

    #endregion
}
}
