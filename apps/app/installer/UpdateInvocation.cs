using System;
using System.Linq;
using System.Text;

namespace AclSetup
{
	internal sealed class UpdateInvocation
	{
		public bool Restart { get; private set; }
		public string[] Arguments { get; private set; }

		public static UpdateInvocation Parse(string[] args)
		{
			int separator = Array.FindIndex(args, arg => IsSwitch(arg, "/ARGS"));
			int optionCount = separator < 0 ? args.Length : separator;
			var options = args.Take(optionCount);
			if (!options.Any(arg => IsSwitch(arg, "/UPDATE")))
				return null;

			var restart = options.Any(arg => IsSwitch(arg, "/R"));
			if (options.Any(arg => !IsSwitch(arg, "/UPDATE") && !IsSwitch(arg, "/P") && !IsSwitch(arg, "/R"))
				|| (separator >= 0 && !restart))
				throw new ArgumentException("ACL 更新参数无效。请从启动器重新发起更新。");

			return new UpdateInvocation
			{
				Restart = restart,
				Arguments = separator < 0 ? new string[0] : args.Skip(separator + 1).ToArray()
			};
		}

		private static bool IsSwitch(string option, string name)
		{
			return string.Equals(option, name, StringComparison.OrdinalIgnoreCase);
		}

		internal static string FormatArguments(string[] arguments)
		{
			return String.Join(" ", arguments.Select(QuoteArgument));
		}

		private static string QuoteArgument(string argument)
		{
			var quoted = new StringBuilder().Append('"');
			int backslashes = 0;
			foreach (char character in argument)
			{
				if (character == '\\')
				{
					backslashes++;
					continue;
				}
				quoted.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
				quoted.Append(character);
				backslashes = 0;
			}
			return quoted.Append('\\', backslashes * 2).Append('"').ToString();
		}
	}
}
