using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using MatjesImager.ViewModels;

namespace MatjesImager.Views
{
    /// <summary>
    /// Interaction logic for PositionsView.xaml
    /// </summary>
    public partial class PositionsView : UserControl
    {
        private PositionsViewModel? Positions => DataContext as PositionsViewModel;

        public PositionsView()
        {
            InitializeComponent();
        }

        private void MarkTop_Click(object sender, RoutedEventArgs e) => Positions?.MarkStackTop();

        private void MarkBottom_Click(object sender, RoutedEventArgs e) => Positions?.MarkStackBottom();

        private void Z1Dorsal_Click(object sender, RoutedEventArgs e) => Positions?.NudgeZ1Ventral(-1);

        private void Z1Ventral_Click(object sender, RoutedEventArgs e) => Positions?.NudgeZ1Ventral(1);

        private void Z2Dorsal_Click(object sender, RoutedEventArgs e) => Positions?.NudgeZ2Ventral(-1);

        private void Z2Ventral_Click(object sender, RoutedEventArgs e) => Positions?.NudgeZ2Ventral(1);
    }
}
