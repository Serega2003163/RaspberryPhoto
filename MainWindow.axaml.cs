using Avalonia.Controls;
using System;

namespace RaspberryPhoto;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void OnExitClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try { Close(); }
        finally { Environment.Exit(0); }
    }
}