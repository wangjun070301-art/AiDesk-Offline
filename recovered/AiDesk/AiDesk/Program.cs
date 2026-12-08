using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AiDesk
{
	internal static class Program
	{
		[DllImport("user32.dll")]
		private static extern bool SetProcessDPIAware();

		[STAThread]
		private static void Main()
		{
			try
			{
				SetProcessDPIAware();
			}
			catch
			{
			}
			Application.EnableVisualStyles();
			Application.SetCompatibleTextRenderingDefault(false);
			try
			{
				Application.Run(new MainForm());
			}
			catch (Exception ex)
			{
				MessageBox.Show("程序无法启动。\r\n\r\n" + ((ex != null) ? ex.ToString() : null), "离线 AI 助手", MessageBoxButtons.OK, MessageBoxIcon.Hand);
			}
			finally
			{
				Environment.Exit(0);
			}
		}
	}
}
