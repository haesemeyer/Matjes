using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using MatjesImager.ViewModels;

namespace MatjesImager.Views
{
    /// <summary>
    /// Interaction logic for ExperimentView.xaml
    /// </summary>
    public partial class ExperimentView : UserControl
    {
        /// <summary>
        /// The view model holding the experiment details and the running experiment. Owned by the shell, which also disposes it
        /// </summary>
        public ExperimentViewModel? Experiment => DataContext as ExperimentViewModel;

        public ExperimentView()
        {
            InitializeComponent();
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            if (Experiment == null)
                return;
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Folder for experiments" };
            if (System.IO.Directory.Exists(Experiment.DestinationFolder))
                dialog.InitialDirectory = Experiment.DestinationFolder;
            if (dialog.ShowDialog(Window.GetWindow(this)) == true)
                Experiment.DestinationFolder = dialog.FolderName;
        }

        private void Start_Click(object sender, RoutedEventArgs e)
        {
            Experiment?.Start();
        }

        private void Stop_Click(object sender, RoutedEventArgs e)
        {
            Experiment?.Stop();
        }

        private void AutoContrast_Click(object sender, RoutedEventArgs e)
        {
            Experiment?.AutoContrast();
        }
    }
}
