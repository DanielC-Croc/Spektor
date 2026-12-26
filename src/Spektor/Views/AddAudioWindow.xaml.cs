using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Spektor.Services;

namespace Spektor.Views;

public partial class AddAudioWindow : Window
{
    public AddAudioWindow(string? initialText = null)
    {
        InitializeComponent();
        WindowAppearance.ApplyDarkTitleBar(this);
        InputBox.Text = initialText ?? "";
        Loaded += (_, _) =>
        {
            InputBox.Focus();
            InputBox.CaretIndex = InputBox.Text.Length;
        };
    }

    public string? Result { get; private set; }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose an audio file",
            Filter = "Audio files|*.mp3;*.m4a;*.aac;*.flac;*.wav;*.ogg;*.oga;*.opus;*.wma;*.mka;*.ac3;*.eac3|All files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            InputBox.Text = dialog.FileName;
            ErrorText.Text = "";
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        Submit();
    }

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Submit();
            e.Handled = true;
        }
    }

    private void Submit()
    {
        var text = InputBox.Text.Trim();
        if (text.Length == 0)
        {
            ErrorText.Text = "Enter a link or choose an audio file.";
            InputBox.Focus();
            return;
        }

        var classified = UrlInspector.Classify(text);
        if (!classified.IsPlayable)
        {
            ErrorText.Text = classified.Error ?? "Enter a valid link or local file.";
            InputBox.Focus();
            return;
        }

        Result = classified.Location;
        DialogResult = true;
        Close();
    }
}
