using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace OmenSuperHub {
  public static class Logger {
    public static readonly string logFileName = "OmenSuperHub.log";
    private static readonly string LogPath
        = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, logFileName);
    private static readonly object FileLock = new object();
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

    // 当前日志达到约 2 MiB 后轮转，最多保留 3 份历史日志。
    private const long MaxLogSizeBytes = 2L * 1024 * 1024;
    private const int MaxBackupFiles = 3;
    private const string HeaderBegin = "===== OmenSuperHub Hardware Info Begin =====";
    private const string HeaderEnd = "===== OmenSuperHub Hardware Info End =====";

    // 节流：相同消息 30 秒内不重复写入文件
    private static string lastMessage = "";
    private static DateTime lastWriteTime = DateTime.MinValue;
    private const int ThrottleSeconds = 30;
    private static string startupHeader = "";

    /// <summary>
    /// 写入普通日志（同时输出控制台 + 文件）
    /// </summary>
    public static void Info(string message) {
      Console.WriteLine(message);
      WriteToFile(message);
    }

    /// <summary>
    /// 写入错误日志（同时输出控制台 + 文件，带 `[ERROR]` 前缀）
    /// </summary>
    public static void Error(string message) {
      Console.WriteLine(message);
      WriteToFile($"[ERROR] {message}");
    }

    /// <summary>
    /// 更新日志顶部的唯一硬件信息块。已有信息块会被替换，普通日志保持不变。
    /// </summary>
    public static void UpdateStartupHeader(IEnumerable<KeyValuePair<string, string>> entries) {
      lock (FileLock) {
        try {
          string newHeader = BuildStartupHeader(entries);
          string existingContent = File.Exists(LogPath) ? File.ReadAllText(LogPath) : "";
          string existingBody = RemoveExistingHeader(existingContent);
          string newContent = newHeader + existingBody;

          // 信息头更新也不允许文件无限增长；轮转时旧文件原样保留，新文件使用新信息头。
          startupHeader = newHeader;
          if (existingBody.Length > 0 && Utf8NoBom.GetByteCount(newContent) > MaxLogSizeBytes) {
            RotateLogFile();
            existingBody = "";
            newContent = newHeader;
          }

          File.WriteAllText(LogPath, newContent, Utf8NoBom);
        } catch (Exception ex) {
          // 日志故障不应影响程序启动或硬件控制。
          Debug.WriteLine($"UpdateStartupHeader failed: {ex}");
        }
      }
    }

    private static void WriteToFile(string line) {
      lock (FileLock) {
        try {
          // 节流：完全相同的行在时间内跳过。
          if (line == lastMessage &&
              (DateTime.Now - lastWriteTime).TotalSeconds < ThrottleSeconds)
            return;

          lastMessage = line;
          lastWriteTime = DateTime.Now;

          string output = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}";
          long incomingBytes = Utf8NoBom.GetByteCount(output);
          if (File.Exists(LogPath)) {
            var fileInfo = new FileInfo(LogPath);
            if (fileInfo.Length > 0 && fileInfo.Length + incomingBytes > MaxLogSizeBytes)
              RotateLogFile();
          }

          File.AppendAllText(LogPath, output, Utf8NoBom);
        } catch (Exception ex) {
          // 原始消息已经输出到控制台；文件写入失败时避免递归记录或导致程序崩溃。
          Debug.WriteLine($"WriteToFile failed: {ex}");
        }
      }
    }

    /// <summary>调用方必须持有 FileLock。</summary>
    private static void RotateLogFile() {
      if (!File.Exists(LogPath))
        return;

      string oldestBackup = GetBackupPath(MaxBackupFiles);
      if (File.Exists(oldestBackup))
        File.Delete(oldestBackup);

      for (int index = MaxBackupFiles - 1; index >= 1; index--) {
        string source = GetBackupPath(index);
        if (!File.Exists(source))
          continue;

        string destination = GetBackupPath(index + 1);
        if (File.Exists(destination))
          File.Delete(destination);
        File.Move(source, destination);
      }

      string firstBackup = GetBackupPath(1);
      if (File.Exists(firstBackup))
        File.Delete(firstBackup);
      File.Move(LogPath, firstBackup);

      // 新活动日志继续携带当前机器信息，避免轮转后丢失诊断上下文。
      if (!string.IsNullOrEmpty(startupHeader))
        File.WriteAllText(LogPath, startupHeader, Utf8NoBom);
    }

    private static string GetBackupPath(int index) {
      string directory = Path.GetDirectoryName(LogPath);
      string baseName = Path.GetFileNameWithoutExtension(logFileName);
      return Path.Combine(directory, $"{baseName}.{index}.log");
    }

    private static string BuildStartupHeader(IEnumerable<KeyValuePair<string, string>> entries) {
      var builder = new StringBuilder();
      builder.Append(HeaderBegin).Append(Environment.NewLine);
      builder.Append("Updated=").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append(Environment.NewLine);

      if (entries != null) {
        foreach (var entry in entries) {
          string key = NormalizeHeaderText(entry.Key);
          if (key.Length == 0)
            continue;
          builder.Append(key).Append('=').Append(NormalizeHeaderText(entry.Value)).Append(Environment.NewLine);
        }
      }

      builder.Append(HeaderEnd).Append(Environment.NewLine);
      return builder.ToString();
    }

    private static string NormalizeHeaderText(string value) {
      if (string.IsNullOrWhiteSpace(value))
        return "Unknown";
      return value.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static string RemoveExistingHeader(string content) {
      if (string.IsNullOrEmpty(content))
        return "";

      // 只移除文件顶部的完整信息块；保留其后所有普通日志。
      while (content.StartsWith(HeaderBegin, StringComparison.Ordinal)) {
        int endIndex = content.IndexOf(HeaderEnd, StringComparison.Ordinal);
        if (endIndex < 0)
          break;

        endIndex += HeaderEnd.Length;
        while (endIndex < content.Length &&
               (content[endIndex] == '\r' || content[endIndex] == '\n'))
          endIndex++;
        content = content.Substring(endIndex);
      }

      return content;
    }
  }
}
