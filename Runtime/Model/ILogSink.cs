namespace ECSave
{
    public enum LogLevel
    {
        Warning,
        Error
    }

    public interface ILogSink
    {
        void Write(LogLevel level, string message);
    }
}
