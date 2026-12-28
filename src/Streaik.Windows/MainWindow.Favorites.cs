using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private enum FavoriteKind { Model, Agent, Skill }

    private string? _favoritesProfile;
    private CatalogFavorites? _favorites;
    private CatalogFavorites Favorites
    {
        get
        {
            var profile = _edition.Profile;
            if (_favorites is not null && _favoritesProfile == profile) return _favorites;
            _favoritesProfile = profile;
            try { return _favorites = _state.ReadCatalogFavorites(profile); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return _favorites = new(); }
        }
    }

    private static HashSet<string> FavoriteKeys(CatalogFavorites favorites, FavoriteKind kind) => kind switch
    {
        FavoriteKind.Model => favorites.Models,
        FavoriteKind.Agent => favorites.Agents,
        FavoriteKind.Skill => favorites.Skills,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private void SetFavorite(FavoriteKind kind, string key, bool value)
    {
        if (_closed) return;
        var favorites = Favorites;
        var keys = FavoriteKeys(favorites, kind);
        if (!(value ? keys.Add(key) : keys.Remove(key))) return;
        try { _state.SaveCatalogFavorites(_edition.Profile, favorites); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Keep the in-session change. */ }
    }

    private CardFavorite FavoriteForCard(FavoriteKind kind, string key, Action? removed = null)
    {
        var profile = _edition.Profile;
        return new(FavoriteKeys(Favorites, kind).Contains(key), value =>
        {
            if (_closed || profile != _edition.Profile) return;
            SetFavorite(kind, key, value);
            if (!value) removed?.Invoke();
        });
    }

    private SelectionFavoriteButton BuildSelectionFavoriteButton(bool agents = false)
    {
        var kind = agents ? FavoriteKind.Agent : FavoriteKind.Model;
        return new(agents, key => FavoriteKeys(Favorites, kind).Contains(key), (key, value) => SetFavorite(kind, key, value));
    }

    private static void RefreshModelFavorites(SelectionFavoriteButton button, IEnumerable<CatalogItem> models) => button.Update(
        models.Select(model => new FavoriteItem(CatalogFavorites.ModelKey(model), ModelPickerPresentation.Label(model), model.Id)));

    private Grid FavoritePickerRow(FrameworkElement picker, SelectionFavoriteButton favorite, FrameworkElement clear, bool clearFirst = false)
    {
        // Constrain the caption first so both icon buttons stay reachable at narrow window widths.
        var row = new Grid { HorizontalAlignment = HorizontalAlignment.Left, ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MaxWidth = 310 });
        var favoriteWidth = new GridLength(36);
        row.ColumnDefinitions.Add(new() { Width = clearFirst ? GridLength.Auto : favoriteWidth });
        row.ColumnDefinitions.Add(new() { Width = clearFirst ? favoriteWidth : GridLength.Auto });
        AddFavoritePicker(row, picker, favorite, clear, clearFirst);
        // The window's AppWindow property can be null by the time the row unloads during shutdown.
        AppWindow? subscribedWindow = null;
        row.Loaded += (_, _) =>
        {
            if (_closed) return;
            if (subscribedWindow is null && AppWindow is { } window)
            {
                window.Changed += WindowChanged;
                subscribedWindow = window;
            }
            FitViewport();
        };
        row.Unloaded += (_, _) =>
        {
            if (subscribedWindow is not { } window) return;
            subscribedWindow = null;
            window.Changed -= WindowChanged;
        };
        row.SizeChanged += (_, _) => FitViewport();
        return row;

        void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidSizeChange) FitViewport();
        }

        void FitViewport()
        {
            if (_closed || subscribedWindow is not { } window || !row.IsLoaded || row.XamlRoot is not { } root) return;
            // The shell can be arranged wider than the native client area at very small sizes.
            var left = row.TransformToVisual(Shell).TransformPoint(default).X;
            row.MaxWidth = Math.Max(0, window.ClientSize.Width / root.RasterizationScale - left - 12);
        }
    }

    private static void AddFavoritePicker(Grid row, FrameworkElement picker, SelectionFavoriteButton favorite, FrameworkElement clear, bool clearFirst)
    {
        picker.HorizontalAlignment = HorizontalAlignment.Stretch;
        FrameworkElement first = clearFirst ? clear : favorite;
        FrameworkElement second = clearFirst ? favorite : clear;
        Grid.SetColumn(first, 1);
        Grid.SetColumn(second, 2);
        row.Children.Add(picker);
        row.Children.Add(first);
        row.Children.Add(second);
    }

    private static string RemoteAgentKey(string id) => RemoteAgentPrefix + id;
}
