using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using ZenkaiBooster.Overlay;
using ZenkaiBooster.ViewModels;

namespace ZenkaiBooster.UI;

/// <summary>Overlay editor panel: live preview, shortcut recording, Enter-to-commit inputs, Esc to close.</summary>
public partial class MainWindow
{
    private OverlayView? _editorPreview;
    private DispatcherTimer? _editorPreviewTimer;

    private void InitOverlayEditor()
    {
        var editor = _vm.OverlayEditor;
        editor.PropertyChanged += OnOverlayEditorPropertyChanged;
        editor.PreviewInvalidated += RefreshEditorPreviewSettings;
        PreviewKeyDown += OnEditorPreviewKeyDown;
    }

    private void OnOverlayEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed || e.PropertyName != nameof(OverlayEditorViewModel.IsOpen)) return;
        if (_vm.OverlayEditor.IsOpen) OpenEditorPreview();
        else CloseEditorPreview();
    }

    private void OpenEditorPreview()
    {
        AnimateIn(OverlayEditorCard, fromY: 10);
        _editorPreview ??= new OverlayView();
        EditorPreviewHost.Content = _editorPreview;
        RefreshEditorPreviewSettings();
        _editorPreviewTimer ??= new DispatcherTimer(DispatcherPriority.Background);
        _editorPreviewTimer.Tick -= OnEditorPreviewTick;
        _editorPreviewTimer.Tick += OnEditorPreviewTick;
        _editorPreviewTimer.Interval = TimeSpan.FromMilliseconds(_vm.OverlayEditor.RefreshIntervalMs);
        _editorPreviewTimer.Start();
        OnEditorPreviewTick(null, EventArgs.Empty);
        UpdateAnimations();
    }

    private void CloseEditorPreview()
    {
        _editorPreviewTimer?.Stop();
        EditorPreviewHost.Content = null;
        UpdateAnimations();
    }

    private void RefreshEditorPreviewSettings()
    {
        if (_editorPreview is null) return;
        var s = _vm.OverlayEditor.CurrentSettings;
        _editorPreview.ApplySettings(s);
        // Place the preview like on screen: the anchor decides the corner inside the preview scene.
        int col = (int)s.Anchor % 3, row = (int)s.Anchor / 3;
        _editorPreview.HorizontalAlignment = col == 0 ? HorizontalAlignment.Left : col == 1 ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        _editorPreview.VerticalAlignment = row == 0 ? VerticalAlignment.Top : row == 1 ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        if (_editorPreviewTimer is not null) _editorPreviewTimer.Interval = TimeSpan.FromMilliseconds(s.RefreshIntervalMs);
        OnEditorPreviewTick(null, EventArgs.Empty);
    }

    private void OnEditorPreviewTick(object? sender, EventArgs e)
    {
        if (_editorPreview is null || _closed) return;
        var data = _vm.Overlay.ReadPreviewData();
        _editorPreview.Update(data);
        EditorPreviewSource.Text = data.IsSample ? "Beispielwerte (keine Live-Messung aktiv)" : "Live-Messwerte";
    }

    private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var editor = _vm.OverlayEditor;
        if (e.Key == Key.Escape && _vm.IsSystemProfileOpen && !editor.IsCapturing)
        {
            _vm.IsSystemProfileOpen = false;
            e.Handled = true;
            return;
        }
        if (!editor.IsOpen) return;
        if (editor.IsCapturing)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (editor.HandleCaptureKey(Keyboard.Modifiers, key)) e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && !_vm.Update.IsOverlayOpen)
        {
            editor.CloseCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>Enter commits a text input (numbers, hex colours) immediately.</summary>
    private void EditorInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox tb) return;
        tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        tb.SelectAll();
        e.Handled = true;
    }
}
