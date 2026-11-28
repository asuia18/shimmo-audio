using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NAudio.CoreAudioApi;
using SHIMMO.AudioControl.Audio;

namespace SHIMMO.AudioControl;

public partial class MainWindow : Window
{
    private const string StartText = "Включить обработку", StopText = "Выключить обработку";
    private readonly AudioProcessor _processor = new();
    private readonly AudioRouter _router;
    private readonly List<Slider> _eqSliders = new();
    private readonly List<TextBlock> _eqLabels = new();
    private bool _ready, _closing;

    public MainWindow()
    {
        InitializeComponent();
        _router = new AudioRouter(_processor);
        _router.Status += SetStatus;
        _router.Failed += msg => RunOnUi(() => { _router.Stop(); StartButton.Content = StartText; StatusText.Text = msg; });
        RefreshButton.Click += (_, _) => LoadDevices();
        BuildEq();
        LoadDevices();
        _ready = true;
        ApplyEffects();
        Closed += (_, _) => { _closing = true; _router.Dispose(); };
    }

    private void RunOnUi(Action a)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        Dispatcher.InvokeAsync(a);
    }
    private void SetStatus(string s) => RunOnUi(() => StatusText.Text = s);

    private void LoadDevices()
    {
        try
        {
            var oldC = (CaptureBox.SelectedItem as MMDevice)?.ID;
            var oldR = (RenderBox.SelectedItem as MMDevice)?.ID;
            var caps = AudioRouter.CaptureDevices();
            var rens = AudioRouter.RenderDevices();
            CaptureBox.ItemsSource = caps;
            RenderBox.ItemsSource = rens;
            CaptureBox.SelectedItem = caps.FirstOrDefault(d => d.ID == oldC) ?? caps.FirstOrDefault();
            RenderBox.SelectedItem = rens.FirstOrDefault(d => d.ID == oldR) ?? rens.FirstOrDefault();
            StatusText.Text = $"Найдено устройств захвата: {caps.Count}; вывода: {rens.Count}.";
        }
        catch (Exception ex) { StatusText.Text = "Не удалось перечислить устройства: " + ex.Message; }
    }

    private void BuildEq()
    {
        string[] labels = { "31", "63", "125", "250", "500", "1k", "2k", "4k", "8k", "16k" };
        for (int i = 0; i < 10; i++)
        {
            var p = new StackPanel { Margin = new Thickness(4) };
            p.Children.Add(new TextBlock { Text = labels[i], HorizontalAlignment = HorizontalAlignment.Center, Foreground = Brushes.White });
            var s = new Slider { Minimum = -12, Maximum = 12, Value = 0, Orientation = Orientation.Vertical, Height = 130, TickFrequency = 3 };
            var val = new TextBlock { Text = "0 dB", HorizontalAlignment = HorizontalAlignment.Center, Foreground = Brushes.Gray };
            int n = i;
            s.ValueChanged += (_, _) => { _processor.EqDb[n] = (float)s.Value; val.Text = $"{s.Value:+0;-0;0} dB"; };
            p.Children.Add(s);
            p.Children.Add(val);
            EqGrid.Children.Add(p);
            _eqSliders.Add(s);
            _eqLabels.Add(val);
        }
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_router.IsRunning) { _router.Stop(); StartButton.Content = StartText; return; }
            if (CaptureBox.SelectedItem is not MMDevice c || RenderBox.SelectedItem is not MMDevice r)
            { StatusText.Text = "Выберите устройства захвата и вывода."; return; }
            ApplyEffects();
            _router.Start(c.ID, r.ID);
            StartButton.Content = StopText;
        }
        catch (Exception ex)
        {
            _router.Stop();
            StartButton.Content = StartText;
            StatusText.Text = "Ошибка запуска аудио: " + ex.Message;
        }
    }

    private void ApplyEffects()
    {
        if (!_ready) return;
        _processor.LevelingEnabled = LevelCheck.IsChecked == true;
        _processor.CompressorEnabled = CompCheck.IsChecked == true;
        _processor.GateEnabled = GateCheck.IsChecked == true;
        _processor.LimiterEnabled = LimiterCheck.IsChecked == true;
        _processor.ThresholdDb = (float)ThresholdSlider.Value;
    }

    private void EffectChanged(object sender, RoutedEventArgs e) => ApplyEffects();

    private void Master_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_processor != null) _processor.MasterGain = (float)(MasterSlider.Value / 100);
        if (MasterValue != null) MasterValue.Text = $"{MasterSlider.Value:0}%";
    }

    private void Dynamics_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_processor != null) _processor.ThresholdDb = (float)ThresholdSlider.Value;
        if (ThresholdValue != null) ThresholdValue.Text = $"{ThresholdSlider.Value:0} dB";
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        var name = (sender as Button)?.Content?.ToString() ?? "";
        float[] eq; float master = 1f;
        switch (name)
        {
            case "Gaming": eq = new[] { 2f, 3f, 1f, -1f, -2f, 0f, 2f, 3f, 2f, 0f }; master = 1.05f; break;
            case "Music": eq = new[] { 2f, 2f, 1f, 0f, -1f, 0f, 1f, 2f, 2f, 1f }; break;
            case "Movies": eq = new[] { 3f, 2f, 0f, -1f, 0f, 1f, 2f, 2f, 1f, 0f }; break;
            case "Voice": eq = new[] { -2f, -1f, 0f, 2f, 3f, 3f, 2f, 1f, 0f, -1f }; break;
            default: eq = new float[10]; break;
        }
        for (int i = 0; i < 10; i++) _eqSliders[i].Value = eq[i]; // слайдер сам обновит процессор и подпись
        MasterSlider.Value = Math.Clamp(master * 100, 0, 200);
        ApplyEffects();
        StatusText.Text = $"Пресет {name} применён.";
    }
}
