using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using AdonisUI.Controls;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse_Conversion;
using FModel.Settings;
using FModel.Services;
using FModel.ViewModels;
using FModel.Views;
using Snooper.Hosting;
using Snooper.Extensions;
using System.Threading;
using System.Threading.Tasks;

namespace FModel.Framework;

public sealed class FModelBridgeHost : IBridgeHost
{
    public string Name => "FModel";
    public string ImGuiIniPath => Path.Combine(UserSettings.Default.CacheDirectory, "snooper.ini");

    public bool CanBrowseAssets => true;

    public Task<IReadOnlyList<AnimationAssetReference>> FindCompatibleAnimationsAsync(
        FGuid skeletonGuid,
        IProgress<AnimationSearchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var provider = ApplicationService.ApplicationView.CUE4Parse.Provider;
        var files = provider.Files.Values
            .Where(file => file.IsUePackage && !file.IsUePackagePayload)
            .ToArray();

        return Task.Run<IReadOnlyList<AnimationAssetReference>>(() =>
        {
            var matches = new List<AnimationAssetReference>();
            var seen = new HashSet<(string Path, string Name)>();
            var filesScanned = 0;
            var candidateAnimations = 0;

            progress?.Report(new AnimationSearchProgress(0, files.Length, 0, 0));

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                filesScanned++;

                try
                {
                    var package = provider.LoadPackage(file);
                    if (package is AbstractUePackage unrealPackage)
                    {
                        for (var i = 0; i < unrealPackage.ExportMapLength; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var export = unrealPackage.ResolvePackageIndex(new FPackageIndex(unrealPackage, i + 1));
                            var exportType = export?.GetObjectType();
                            if (export is null || exportType is null || !typeof(UAnimationAsset).IsAssignableFrom(exportType))
                                continue;

                            candidateAnimations++;
                            if (export.Object?.Value is not UAnimationAsset animation)
                                continue;
                            if (animation.Skeleton?.Load<USkeleton>()?.Guid != skeletonGuid)
                                continue;

                            var path = animation.GetCleanPath() ?? file.Path;
                            if (seen.Add((path, animation.Name)))
                                matches.Add(new AnimationAssetReference(path, animation.Name));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Some packages cannot be parsed with the current game's mappings.
                }

                if (filesScanned % 32 == 0 || filesScanned == files.Length)
                    progress?.Report(new AnimationSearchProgress(filesScanned, files.Length, candidateAnimations, matches.Count));
            }

            return matches
                .OrderBy(animation => animation.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(animation => animation.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }, cancellationToken);
    }

    public UAnimationAsset LoadAnimation(AnimationAssetReference animation)
    {
        var provider = ApplicationService.ApplicationView.CUE4Parse.Provider;
        return provider.LoadPackageObject<UAnimationAsset>(animation.Path, animation.Name);
    }

    public ExportSession Session => ExportSessionViewModel.Instance.Session;
    public void ShowExportSession()
    {
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var window = Helper.GetWindow<AdonisWindow>("Export Session", () => new ExportSessionWindow().Show());
            window.Topmost = true;
            window.Topmost = false;
        });
    }

#if DEBUG
    public bool SuppressViewerLogs
    {
        get => UserSettings.Default.SuppressViewerLogs;
        set
        {
            UserSettings.Default.SuppressViewerLogs = value;
            UserSettings.Save();
        }
    }
#endif
}
