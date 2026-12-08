using System.CommandLine;
using System.CommandLine.Help;
using Spectre.Console;

namespace DstServerQuery.Web.Helpers.Commands;

public class AppcalitionCommand : RootCommand
{
    private readonly InvocationConfiguration invocationConfiguration = new()
    {
        EnableDefaultExceptionHandler = false, // 异常由InvokeAsync统一输出
    };

    public bool IsExit { get; set; }

    public AppcalitionCommand(IServiceProvider serviceProvider)
    {
        // 支持直接输入help查看帮助
        Options.OfType<HelpOption>().First().Aliases.Add("help");

        AddClear();
        AddStop();
        Subcommands.Add(new GCCommand());
        Subcommands.Add(new DstCommand(serviceProvider));
    }

    /// <summary>
    /// 解析并执行命令, 解析失败时输出错误和可用的补全项
    /// </summary>
    public async Task InvokeAsync(string commandLine)
    {
        var parseResult = Parse(commandLine);

        if (parseResult.Errors.Count > 0)
        {
            if (parseResult.Tokens.Count != 0)
            {
                if (parseResult.UnmatchedTokens.Count > 0)
                {
                    AnsiConsole.MarkupLine("[red]{0}[/]", Markup.Escape($"无法识别的命令或参数: {parseResult.UnmatchedTokens[0]}"));
                }
                else
                {
                    AnsiConsole.MarkupLine("[red]缺少参数[/]");
                }
            }

            // 列出当前命令可用的子命令和选项
            var command = parseResult.CommandResult.Command;
            var targets = command.Subcommands.Where(v => !v.Hidden).Select(v => (v.Name, v.Description))
                .Concat(command.Options.Where(v => !v.Hidden).Select(v => (v.Name, v.Description)));
            foreach (var (name, description) in targets)
            {
                AnsiConsole.MarkupLine($"  [blue]{Markup.Escape(name)}[/]   {Markup.Escape(description ?? "")}");
            }
            return;
        }

        try
        {
            await parseResult.InvokeAsync(invocationConfiguration);
        }
        catch (Exception exception)
        {
            AnsiConsole.Write(new Panel(Markup.Escape(exception.ToString()))
            {
                Header = new PanelHeader("命令执行异常"),
                BorderStyle = new Style(Color.Red),
                Expand = true
            });
        }
    }

    public void AddClear()
    {
        var clearCommand = new Command("clear", "清空控制台");
        clearCommand.SetAction(_ =>
        {
            AnsiConsole.Clear();
        });

        Subcommands.Add(clearCommand);
    }

    public void AddStop()
    {
        var exitCommand = new Command("stop", "退出");
        exitCommand.Aliases.Add("exit");
        exitCommand.Aliases.Add("quit");
        exitCommand.SetAction(_ =>
        {
            IsExit = true;
        });

        Subcommands.Add(exitCommand);
    }
}
