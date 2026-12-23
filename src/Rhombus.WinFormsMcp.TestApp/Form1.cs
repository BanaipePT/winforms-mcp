namespace Rhombus.WinFormsMcp.TestApp;

public partial class Form1 : Form {
    public Form1() {
        InitializeComponent();
    }

    public async Task<int> CompleteOnUiThreadAsync() {
        await Task.Delay(25);
        return InvokeRequired ? -1 : 42;
    }
}
