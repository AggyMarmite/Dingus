using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Dingus.Models;
using Dingus.Services;

namespace Dingus.Views;

/// <summary>
/// "Merge a category" (Settings → Your merges, or right-click a Live TV category): puts one of the playlist's Live TV
/// categories into another, its matching channels becoming extra sources for theirs.
/// </summary>
public partial class MergeCategoryWindow : Window
{
    string _from, _into;
    bool _pickingInto;
    List<Category> _choices = new();

    public static void Open(Window owner, string from)
    {
        if (DataService.Instance.Catalog.LiveCategories.Count < 2)
        {
            MainWindow.Instance?.ShowToast("There's nothing to merge yet – refresh your playlist first");
            return;
        }
        var w = new MergeCategoryWindow(from) { Owner = owner ?? MainWindow.Instance };
        w.ShowDialog();
    }

    internal MergeCategoryWindow(string from, string into = null)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindow.ApplyDarkTitleBar(this);
        _from = from;
        var merges = DataService.Instance.Active?.CategoryMerges;
        if (into != null && DataService.Instance.CanMerge(from, into)) _into = into;
        else if (from != null && merges != null && merges.TryGetValue(from, out var was) && DataService.Instance.CanMerge(from, was)) _into = was;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (Picker.Visibility == Visibility.Visible) ShowForm(); else DialogResult = false;
            e.Handled = true;
        };
        ShowForm();
        Loaded += (_, _) => { if (_from == null) ShowPicker(false); else IntoField.Focus(); };
    }

    void ShowForm()
    {
        Picker.Visibility = Visibility.Collapsed;
        Form.Visibility = Visibility.Visible;
        var ds = DataService.Instance;
        FromText.Text = _from == null ? "Choose a category" : ds.LiveCategoryName(_from) ?? _from;
        IntoText.Text = _into == null ? "Choose a category" : ds.LiveCategoryName(_into) ?? _into;
        FromText.Foreground = (System.Windows.Media.Brush)FindResource(_from == null ? "MutedBrush" : "TextBrush");
        IntoText.Foreground = (System.Windows.Media.Brush)FindResource(_into == null ? "MutedBrush" : "TextBrush");
        Preview.Text = ds.MergePreviewText(_from, _into);
        MergeButton.IsEnabled = ds.CanMerge(_from, _into);
    }

    void ShowPicker(bool into)
    {
        _pickingInto = into;
        var ds = DataService.Instance;
        _choices = into ? ds.MergeTargets(_from) : ds.ShownLiveCategories();
        PickerHeading.Text = into ? $"Merge {ds.LiveCategoryName(_from) ?? "it"} into…" : "Which category do you want to merge?";
        Form.Visibility = Visibility.Collapsed;
        Picker.Visibility = Visibility.Visible;
        PickerSearch.Text = "";
        Fill();
        PickerSearch.Focus();
    }

    void Fill()
    {
        var q = PickerSearch.Text.Trim();
        var list = q.Length == 0 ? _choices : _choices.Where(c => c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        PickerList.ItemsSource = list;
        var current = _pickingInto ? _into : _from;
        PickerList.SelectedItem = list.FirstOrDefault(c => c.Id == current) ?? list.FirstOrDefault();
        if (PickerList.SelectedItem != null) PickerList.ScrollIntoView(PickerList.SelectedItem);
    }

    void Pick(Category c)
    {
        if (c == null) return;
        if (_pickingInto) _into = c.Id;
        else
        {
            _from = c.Id;
            if (_into != null && !DataService.Instance.CanMerge(_from, _into)) _into = null;
            var merges = DataService.Instance.Active?.CategoryMerges;
            if (_into == null && merges != null && merges.TryGetValue(_from, out var was) && DataService.Instance.CanMerge(_from, was)) _into = was;
        }
        ShowForm();
        // Straight on to the other one, if it's still to choose.
        if (!_pickingInto && _into == null) ShowPicker(true);
        else MergeButton.Focus();
    }

    void FromField_Click(object sender, RoutedEventArgs e) => ShowPicker(false);

    void IntoField_Click(object sender, RoutedEventArgs e)
    {
        if (_from == null) ShowPicker(false); else ShowPicker(true);
    }

    void PickerBack_Click(object sender, RoutedEventArgs e) => ShowForm();

    void PickerSearch_Changed(object sender, TextChangedEventArgs e) => Fill();

    void PickerSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && PickerList.Items.Count > 0)
        {
            PickerList.Focus();
            (PickerList.ItemContainerGenerator.ContainerFromItem(PickerList.SelectedItem) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter) { Pick(PickerList.SelectedItem as Category); e.Handled = true; }
    }

    void PickerList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Pick(PickerList.SelectedItem as Category); e.Handled = true; }
    }

    void PickerList_Click(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(PickerList, e.OriginalSource as DependencyObject) is ListBoxItem item)
            Pick(item.DataContext as Category);
    }

    async void Merge_Click(object sender, RoutedEventArgs e)
    {
        var ds = DataService.Instance;
        if (!ds.CanMerge(_from, _into)) return;
        string from = _from, into = _into;
        var fromName = ds.LiveCategoryName(from);
        var intoName = ds.LiveCategoryName(into);
        DialogResult = true;
        await ds.SetCategoryMergeAsync(from, into);
        MainWindow.Instance?.ShowToast($"{fromName} merged into {intoName}  ·  undo in Settings → Your merges");
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
