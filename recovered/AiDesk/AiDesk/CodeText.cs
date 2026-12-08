using System;

namespace AiDesk
{
	internal static class CodeText
	{
		public static string ExtractFence(string answer)
		{
			string text = (answer ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
			int num = text.IndexOf("```", StringComparison.Ordinal);
			if (num >= 0)
			{
				int num2 = text.IndexOf('\n', num);
				if (num2 >= 0)
				{
					int num3 = text.IndexOf("```", num2 + 1, StringComparison.Ordinal);
					if (num3 >= 0)
					{
						return text.Substring(num2 + 1, num3 - num2 - 1).Trim();
					}
				}
			}
			return text.Trim();
		}
	}
}
