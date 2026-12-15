using System;
using System.Windows;
using System.Windows.Controls;
using MatjesImager.ViewModels;

namespace MatjesImager.Views
{
    /// <summary>
    /// Interaction logic for RoiView.xaml
    /// </summary>
    public partial class RoiView : UserControl
    {
        /// <summary>
        /// The view model of the ROI step. Owned by the shell, which also disposes it
        /// </summary>
        public RoiViewModel? Roi => DataContext as RoiViewModel;

        public RoiView()
        {
            InitializeComponent();
        }

        private void ShowFullSensor_Click(object sender, RoutedEventArgs e)
        {
            Roi?.ShowFullSensor();
        }

        private void ShowAcceptedRoi_Click(object sender, RoutedEventArgs e)
        {
            Roi?.ShowAcceptedRoi();
        }

        private void CenterVertically_Click(object sender, RoutedEventArgs e)
        {
            Roi?.Center(horizontally: false, vertically: true);
        }

        private void CenterHorizontally_Click(object sender, RoutedEventArgs e)
        {
            Roi?.Center(horizontally: true, vertically: false);
        }

        private void SetRows_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: int rows })
                Roi?.SetRows(rows);
        }

        private void Accept_Click(object sender, RoutedEventArgs e)
        {
            Roi?.Accept();
        }

        private void Revert_Click(object sender, RoutedEventArgs e)
        {
            Roi?.Revert();
        }

        private void Measure_Click(object sender, RoutedEventArgs e)
        {
            Roi?.MeasureMaxFrameRate();
        }
    }
}
