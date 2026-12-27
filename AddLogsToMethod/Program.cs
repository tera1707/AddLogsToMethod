namespace AddLogsToMethod;

internal class Program
{
    static AnotherClass ac = new();
    static void Main(string[] args)
    {
        LogMethod();
    }

    static void LogMethod()
    {
        Console.WriteLine($"Main LogMethod()");

        ac.LogMethod();
    }
}

internal class AnotherClass
{
    public void LogMethod()
    {
        Console.WriteLine("AnotherClass LogMethod()");
    }
}