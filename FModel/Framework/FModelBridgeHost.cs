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

    public Task<IReadOnlyList<UAnimationAsset>> FindCompatibleAnimationsAsync(FGuid skeletonGuid, CancellationToken cancellationToken = default)
    {
        var provider = ApplicationService.ApplicationView.CUE4Parse.Provider;
        return Task.Run<IReadOnlyList<UAnimationAsset>>(() =>
        {
            var matches = new List<UAnimationAsset>();
            foreach (var file in provider.Files.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!file.IsUePackage || file.IsUePackagePayload) continue;

                try
                {
                    var package = provider.LoadPackage(file);
                    if (package is not AbstractUePackage unrealPackage) continue;

                    for (var i = 0; i < package.ExportMapLength; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var export = new FPackageIndex(package, i + 1).ResolvedObject;
                        if (export?.Class is not { } exportClass) continue;

                        // Class inspection avoids deserializing every export in the game.
                        if (unrealPackage.ConstructObject(exportClass, package) is not UAnimationAsset) continue;
                        if (export.Object?.Value is not UAnimationAsset animation) continue;
                        if (animation.Skeleton?.Load<USkeleton>()?.Guid == skeletonGuid)
                            matches.Add(animation);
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
            }

            return matches
                .DistinctBy(animation => (animation.GetCleanPath(), animation.Name))
                .OrderBy(animation => animation.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }, cancellationToken);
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
