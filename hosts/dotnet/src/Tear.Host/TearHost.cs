namespace Tear.Host;

/// <summary>Serves tests to <c>tear test</c>.</summary>
public static class TearHost
{
    /// <summary>
    /// Serves the tests on the channel tear gave this process, until tear hangs up. This is a host
    /// program's whole <c>Main</c>: <c>await TearHost.ServeAsync(new OrdersTest());</c>
    /// </summary>
    /// <exception cref="IOException">The channel broke, or tear named one that can't be used.</exception>
    public static Task ServeAsync(params TearTest[] tests)
    {
        var channel = HostChannel.FromEnvironment(Environment.GetEnvironmentVariable);
        HostChannel.ForgetEnvironment();
        return Serve(tests, channel);
    }

    /// <summary>
    /// Dials a tear that is listening (<c>tear test --listen</c>) and serves the tests there. Use it
    /// when something else starts the process, such as a debugger or a container.
    /// </summary>
    /// <param name="target">tear's address: loopback TCP or a Unix socket's path.</param>
    /// <param name="tests">The tests to serve.</param>
    /// <param name="hostName">The name to say hello as; <c>TEAR_HOST</c>, else <c>main</c>.</param>
    /// <param name="token">The run's token; <c>TEAR_SOCKET_TOKEN</c> when null.</param>
    /// <exception cref="IOException">tear isn't there, or the channel broke.</exception>
    public static Task ConnectAsync(string target, IReadOnlyList<TearTest> tests, string? hostName = null, string? token = null) =>
        Serve(tests, HostChannel.Dial(
            target,
            hostName ?? Environment.GetEnvironmentVariable("TEAR_HOST"),
            token ?? Environment.GetEnvironmentVariable("TEAR_SOCKET_TOKEN"),
            Environment.GetEnvironmentVariable));

    /// <summary>
    /// The loop gets a thread of its own. It blocks while the app runs, and a pool thread that
    /// blocks would look like the app still working.
    /// </summary>
    private static Task Serve(IReadOnlyList<TearTest> tests, HostChannel channel)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try
            {
                using (channel)
                {
                    new ServeLoop(tests, channel.ReadLine, channel.Write).Run();
                }

                done.SetResult();
            }
            catch (ProtocolException error)
            {
                Console.Error.WriteLine("tear host: " + error.Message);
                done.SetException(new IOException("the host protocol ended with an error: " + error.Message, error));
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
        })
        {
            Name = "tear host",
        }.Start();
        return done.Task;
    }
}
