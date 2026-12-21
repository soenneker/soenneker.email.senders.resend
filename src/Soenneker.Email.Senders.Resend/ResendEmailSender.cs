using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Email.Senders.Abstract;
using Soenneker.Extensions.Configuration;
using Soenneker.Extensions.ValueTask;
using Soenneker.Messages.Email;
using Soenneker.Resend.Emails.Abstract;
using Soenneker.Utils.Json;
using Soenneker.Utils.Template.Abstract;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.String;
using Soenneker.Enums.Email.Format;

namespace Soenneker.Email.Senders.Resend;

/// <inheritdoc cref="IEmailSender" />
public sealed class ResendEmailSender : IEmailSender
{
    private readonly IResendEmailsUtil _resendEmailsUtil;
    private readonly ILogger<ResendEmailSender> _logger;
    private readonly ITemplateUtil _templateUtil;
    private readonly bool _enabled;

    private const string _defaultTemplate = "default.html";
    private readonly string _defaultAddress;
    private readonly string _defaultName;
    private readonly string _defaultFrom;
    private static readonly string _resourcesRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "LocalResources", "Email"));
    private static readonly string _templatesRoot = Path.Combine(_resourcesRoot, "Templates") + Path.DirectorySeparatorChar;
    private static readonly string _contentsRoot = Path.Combine(_resourcesRoot, "Contents") + Path.DirectorySeparatorChar;
    private static readonly string _defaultTemplatePath = Path.Combine(_templatesRoot, _defaultTemplate);

    public ResendEmailSender(IResendEmailsUtil resendEmailsUtil, IConfiguration configuration, ILogger<ResendEmailSender> logger, ITemplateUtil templateUtil)
    {
        _resendEmailsUtil = resendEmailsUtil;
        _logger = logger;
        _templateUtil = templateUtil;

        _enabled = bool.Parse(configuration.GetStringStrict("Email:Enabled"));
        _defaultAddress = configuration.GetStringStrict("Email:DefaultAddress");
        _defaultName = configuration.GetStringStrict("Email:DefaultName");

        _defaultFrom = _defaultName.HasContent() ? $"{_defaultName} <{_defaultAddress}>" : _defaultAddress;
    }

    public Task<bool> Send(string messageContent, string type, CancellationToken cancellationToken = default)
    {
        if (!_enabled)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("{name} has been disabled from config", nameof(ResendEmailSender));
            return Task.FromResult(false);
        }

        var msgModel = JsonUtil.Deserialize<EmailMessage>(messageContent, LibraryJsonContext.Get<EmailMessage>());

        if (msgModel is null)
            throw new InvalidOperationException($"Service bus message was not a {nameof(EmailMessage)}");

        return Send(msgModel, cancellationToken);
    }

    public async Task<bool> Send(EmailMessage message, CancellationToken cancellationToken = default)
    {
        if (!_enabled)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("{name} has been disabled from config", nameof(ResendEmailSender));
            return false;
        }

        string html = await BuildHtml(message, cancellationToken)
            .NoSync();

        string address = message.Address ?? _defaultAddress;
        string? name = message.Name ?? _defaultName;
        string from = message.Name is null && message.Address is null
            ? _defaultFrom
            : name.HasContent() ? $"{name} <{address}>" : address;

        List<string>? replyTo = null;
        if (message.ReplyTo.HasContent())
        {
            replyTo = [message.ReplyTo];
        }

        string? providerId = message.Format == EmailFormat.Plaintext
            ? await _resendEmailsUtil.Send(from, message.To, message.Subject, null, html, message.Cc, message.Bcc, replyTo, null, null, null, cancellationToken)
                                     .NoSync()
            : await _resendEmailsUtil.Send(from, message.To, message.Subject, html, null, message.Cc, message.Bcc, replyTo, null, null, null, cancellationToken)
                                     .NoSync();

        return providerId is not null;
    }

    private ValueTask<string> BuildHtml(EmailMessage message, CancellationToken cancellationToken)
    {
        message.TemplateFileName ??= _defaultTemplate;

        string templateFilePath = message.TemplateFileName == _defaultTemplate
            ? _defaultTemplatePath
            : ResolveResourceFile(_templatesRoot, message.TemplateFileName, "template");

        string? contentFilePath = null;

        if (message.ContentFileName != null)
            contentFilePath = ResolveResourceFile(_contentsRoot, message.ContentFileName, "content");

        Dictionary<string, object> tokens = message.Tokens is null
            ? new Dictionary<string, object>(capacity: 1)
            : CopyTokens(message.Tokens);
        tokens["subject"] = message.Subject;

        if (contentFilePath != null)
            return _templateUtil.RenderWithContent(templateFilePath, tokens, contentFilePath, "bodyText", message.Partials, cancellationToken);

        return _templateUtil.Render(templateFilePath, tokens, message.Partials, cancellationToken);
    }

    private static Dictionary<string, object> CopyTokens(Dictionary<string, string> source)
    {
        // The smallest dictionary already has room for three entries.
        int capacity = source.Count;
        if (capacity >= 3 && !source.ContainsKey("subject"))
            capacity++;

        var tokens = new Dictionary<string, object>(capacity, source.Comparer);
        foreach (KeyValuePair<string, string> token in source)
            tokens.Add(token.Key, token.Value);

        return tokens;
    }

    private static string ResolveResourceFile(string fullRoot, string relativePath, string description)
    {
        string fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));

        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The email {description} file must be located under {fullRoot}");

        return fullPath;
    }
}
