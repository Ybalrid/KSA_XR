using Brutal.Logging;

namespace KSA.XR
{
	/// <summary>
	/// Provides thread-safe logging to the system console or the KSA log.
	/// </summary>
	/// <remarks>Supports messages, warnings, and errors, with optional tags for identifying log entries.</remarks>
	internal class Logger
	{
		/// <summary>
		/// Specifies the destination for log messages.
		/// </summary>
		public enum Sink
		{
			SystemConsole,
			KsaLog
		};
		
		/// <summary>
		/// Sets the destination for log messages.
		/// </summary>
		/// <param name="newSink">Where future log messages will be sent</param>
		public static void SetSink(Sink newSink)
		{
			sink = newSink;
		}


		/// <summary>
		/// We have 3 sink methods we expose for general messages, warnings, and actual errors. Internally we use this to redirect flow to the right destination.
		/// </summary>
		private enum LogLevel
		{
			Message,
			Warning,
			Error
		}

		private static ConsoleColor GetColorForLogLevel(LogLevel level)
		{
			switch (level)
			{
				case LogLevel.Message:
					return ConsoleColor.White;
				case LogLevel.Warning:
					return ConsoleColor.Yellow;
				case LogLevel.Error:
					return ConsoleColor.Red;
				default:
					return ConsoleColor.White;
			}
		}

		private static Sink sink = Sink.SystemConsole;

		private static Mutex logMut = new Mutex();

		public static void warning(string warning, string? tag = null)
		{
			logMut.WaitOne();
			PrintToLog(warning, tag, LogLevel.Warning);
			logMut.ReleaseMutex();
		}

		public static void error(string error, string? tag = null)
		{
			logMut.WaitOne();
			PrintToLog(error, tag, LogLevel.Error);
			logMut.ReleaseMutex();
		}

		public static void message(string message, string? tag = null)
		{
			logMut.WaitOne();
			PrintToLog(message, tag, LogLevel.Message);
			logMut.ReleaseMutex();
		}

		private static void PrintToLog(string text, string? tag, LogLevel level)
		{
			var textColor = GetColorForLogLevel(level);

			switch (sink)
			{
				case Sink.SystemConsole:
					writeTag(tag);

					var bgRestore = Console.BackgroundColor;
					var fgRestore = Console.ForegroundColor;

					Console.BackgroundColor = ConsoleColor.Black;
					Console.ForegroundColor = textColor;

					Console.WriteLine(text);

					Console.BackgroundColor = bgRestore;
					Console.ForegroundColor = fgRestore;
					break;
				case Sink.KsaLog:
					var formattedText = tag == null ? $"[KSA_XR] {text}" : $"[KSA_XR {tag}] {text}";
					switch (level)
					{
						case LogLevel.Message:
							DefaultCategory.Log.Info(formattedText);
							break;
						case LogLevel.Warning:
							DefaultCategory.Log.Warning(formattedText);
							break;
						case LogLevel.Error:
							DefaultCategory.Log.Error(formattedText);
							break;
					}
					break;
			}
		}

		private static void writeTag(string? extra = null)
		{
			var bgRestore = Console.BackgroundColor;
			var fgRestore = Console.ForegroundColor;

			Console.BackgroundColor = ConsoleColor.Black;
			Console.ForegroundColor = ConsoleColor.Magenta;
			Console.Write("[KSA_XR");
			if (extra != null)
				Console.Write($" {extra}");
			Console.Write("] ");
			Console.BackgroundColor = bgRestore;
			Console.ForegroundColor = fgRestore;
		}

	}
}
