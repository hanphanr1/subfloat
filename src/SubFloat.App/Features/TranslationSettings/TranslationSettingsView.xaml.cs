using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SubFloat.App.Features.TranslationPreferences;

/// <summary>
/// Translation page. The API key box is not data-bound: its text is handed to the view model once on "Save key" and the
/// box is cleared on success, so the stored key never flows back into the UI.
/// </summary>
public partial class TranslationSettingsView : UserControl
{
    private bool _savingKey;

    public TranslationSettingsView(TranslationSettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private TranslationSettingsViewModel? ViewModel => DataContext as TranslationSettingsViewModel;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (ViewModel is { } vm)
        {
            _ = vm.LoadAsync();
        }
    }

    // A typed but unsaved key is not kept around after the page is hidden or replaced.
    private void OnUnloaded(object sender, RoutedEventArgs e) => ApiKeyBox.Clear();

    // Nor once the user moves to the local translator (the key panel collapses without unloading) or removes the key.
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TranslationSettingsViewModel vm)
        {
            return;
        }

        if ((e.PropertyName == nameof(TranslationSettingsViewModel.IsLocalSelected) && vm.IsLocalSelected)
            || (e.PropertyName == nameof(TranslationSettingsViewModel.IsKeySaved) && !vm.IsKeySaved))
        {
            ApiKeyBox.Clear();
        }
    }

    private void OnSaveKeyClick(object sender, RoutedEventArgs e) => _ = SaveKeyAsync();

    private void OnApiKeyBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SaveKeyAsync();
        }
    }

    private async Task SaveKeyAsync()
    {
        if (_savingKey || ViewModel is not { } vm)
        {
            return;
        }

        _savingKey = true;
        try
        {
            if (await vm.SaveApiKeyAsync(ApiKeyBox.Password))
            {
                ApiKeyBox.Clear();
            }
        }
        catch (ObjectDisposedException)
        {
            // The page was closed while the key was being stored.
        }
        finally
        {
            _savingKey = false;
        }
    }

    private void OnConsentLayerVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Focus starts on "Don't send" so Enter never agrees by accident; Esc also declines.
        if (e.NewValue is true)
        {
            Dispatcher.BeginInvoke(() => ConsentDeclineButton.Focus());
        }
    }
}
