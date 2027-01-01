using System.Windows;

namespace MethodDisplayGui
{
    public partial class RectangleNameDialog : Window
    {
        public string RectangleName => NameTextBox.Text;

        public RectangleNameDialog()
        {
            InitializeComponent();
            Loaded += (_, _) => NameTextBox.Focus();
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }
    }
}
