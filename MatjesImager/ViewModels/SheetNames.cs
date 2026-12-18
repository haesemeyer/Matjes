using MatjesImager.Properties;

namespace MatjesImager.ViewModels
{
    /// <summary>
    /// Names of the two light sheets by their role in the preparation, so that the UI does not speak of sheet 1 and sheet 2.
    /// Set in the user settings Sheet1Name and Sheet2Name. Bind in XAML with {x:Static ViewModels:SheetNames.Sheet1}
    /// </summary>
    public static class SheetNames
    {
        /// <summary>
        /// Name of light sheet 1 (scan-head 1)
        /// </summary>
        public static string Sheet1 => Fallback(Settings.Default.Sheet1Name, "Sheet 1");

        /// <summary>
        /// Name of light sheet 2 (scan-head 2)
        /// </summary>
        public static string Sheet2 => Fallback(Settings.Default.Sheet2Name, "Sheet 2");

        private static string Fallback(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
    }
}
