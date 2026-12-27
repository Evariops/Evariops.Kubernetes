using System.Security.Cryptography.X509Certificates;
using System.Text;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Yaml;

namespace Evariops.Kubernetes;

/// <summary>A context of a kubeconfig: which cluster, which user, which namespace.</summary>
/// <param name="Name">The context's name.</param>
/// <param name="Cluster">The cluster's name.</param>
/// <param name="User">The user's name.</param>
/// <param name="Namespace">The namespace, if the context sets one.</param>
public sealed record KubeconfigContext(string Name, string Cluster, string User, string? Namespace);

/// <summary>
/// A kubeconfig, read without YamlDotNet (PLAN §4.4): its contexts, clusters and users, and the connection options of
/// a context. Several files merge as kubectl merges them (<c>KUBECONFIG</c>): for each name, the first file that defines
/// it wins; the current context comes from the first file that sets one. Paths in a file resolve against its directory.
/// </summary>
/// <remarks>
/// Supported: certificate authorities (file or data), client certificates (file or data), tokens, token files (which
/// win over a token, as in client-go),
/// <c>exec</c> credential plugins, impersonation (<c>as</c>, <c>as-uid</c>, <c>as-groups</c>, <c>as-user-extra</c>, within
/// the limits of <see cref="Impersonation"/>), <c>tls-server-name</c>, <c>proxy-url</c>, <c>insecure-skip-tls-verify</c>.
/// <c>auth-provider</c> and basic authentication are refused with a message that says what to use instead.
/// </remarks>
public sealed class Kubeconfig
{
    private readonly Dictionary<string, (YamlMapping Value, string? Directory)> _clusters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (YamlMapping Value, string? Directory)> _users = new(StringComparer.Ordinal);
    private readonly Dictionary<string, KubeconfigContext> _contexts = new(StringComparer.Ordinal);
    private readonly List<string> _contextNames = [];

    private Kubeconfig()
    {
    }

    /// <summary>The context used when none is named.</summary>
    public string? CurrentContext { get; private set; }

    /// <summary>The names of the contexts, in the order of the files.</summary>
    public IReadOnlyList<string> Contexts => _contextNames;

    /// <summary>A context by name.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The context; <see langword="null"/> when there is none of that name.</returns>
    public KubeconfigContext? GetContext(string name) => _contexts.TryGetValue(name, out KubeconfigContext? context) ? context : null;

    /// <summary>Reads the files of <c>KUBECONFIG</c>, or <c>~/.kube/config</c> when it is not set.</summary>
    /// <returns>The merged kubeconfig.</returns>
    /// <exception cref="FileNotFoundException">No kubeconfig file exists.</exception>
    public static Kubeconfig Load()
        => Load(Environment.GetEnvironmentVariable("KUBECONFIG"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static Kubeconfig Load(string? kubeconfigVariable, string? home)
    {
        var files = new List<string>();
        if (!string.IsNullOrEmpty(kubeconfigVariable))
        {
            foreach (string path in kubeconfigVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (File.Exists(path))
                {
                    files.Add(path); // kubectl skips the files of KUBECONFIG that do not exist
                }
            }
        }
        else if (!string.IsNullOrEmpty(home) && File.Exists(Path.Combine(home, ".kube", "config")))
        {
            files.Add(Path.Combine(home, ".kube", "config"));
        }
        if (files.Count == 0)
        {
            throw new FileNotFoundException(string.IsNullOrEmpty(kubeconfigVariable)
                ? "No kubeconfig: ~/.kube/config does not exist and KUBECONFIG is not set."
                : $"No kubeconfig: none of the files of KUBECONFIG ({kubeconfigVariable}) exists.");
        }
        var kubeconfig = new Kubeconfig();
        foreach (string file in files)
        {
            kubeconfig.Merge(File.ReadAllText(file), Path.GetDirectoryName(Path.GetFullPath(file)), file);
        }
        return kubeconfig;
    }

    /// <summary>Reads a kubeconfig file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The kubeconfig.</returns>
    public static Kubeconfig LoadFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var kubeconfig = new Kubeconfig();
        kubeconfig.Merge(File.ReadAllText(path), Path.GetDirectoryName(Path.GetFullPath(path)), path);
        return kubeconfig;
    }

    /// <summary>Reads a kubeconfig from its text, YAML or JSON.</summary>
    /// <param name="text">The kubeconfig.</param>
    /// <param name="baseDirectory">The directory its relative paths resolve against.</param>
    /// <returns>The kubeconfig.</returns>
    public static Kubeconfig Parse(string text, string? baseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var kubeconfig = new Kubeconfig();
        kubeconfig.Merge(text, baseDirectory, "kubeconfig");
        return kubeconfig;
    }

    private void Merge(string text, string? directory, string source)
    {
        YamlNode node;
        try
        {
            node = YamlReader.Read(text);
        }
        catch (YamlException exception)
        {
            throw new YamlException($"{source}: {exception.Message}", exception);
        }
        if (node is not YamlMapping root)
        {
            throw new YamlException($"{source}: a kubeconfig is a mapping.");
        }
        MergeNamed(root, "clusters", "cluster", directory, _clusters);
        MergeNamed(root, "users", "user", directory, _users);
        if (root["contexts"] is YamlSequence contexts)
        {
            foreach (YamlNode item in contexts.Items)
            {
                if (item is YamlMapping entry && entry.Scalar("name") is { } name && entry["context"] is YamlMapping context
                    && !_contexts.ContainsKey(name))
                {
                    _contexts[name] = new KubeconfigContext(name, context.Scalar("cluster") ?? "", context.Scalar("user") ?? "", context.Scalar("namespace"));
                    _contextNames.Add(name);
                }
            }
        }
        if (CurrentContext is null && root.Scalar("current-context") is { Length: > 0 } current)
        {
            CurrentContext = current;
        }
    }

    private static void MergeNamed(YamlMapping root, string listKey, string itemKey, string? directory, Dictionary<string, (YamlMapping, string?)> into)
    {
        if (root[listKey] is not YamlSequence list)
        {
            return;
        }
        foreach (YamlNode item in list.Items)
        {
            if (item is YamlMapping entry && entry.Scalar("name") is { } name && !into.ContainsKey(name))
            {
                into[name] = (entry[itemKey] as YamlMapping ?? new YamlMapping(), directory);
            }
        }
    }

    /// <summary>The connection options of a context.</summary>
    /// <param name="context">The context; the current one when <see langword="null"/>.</param>
    /// <param name="time">The clock of the token sources.</param>
    /// <returns>The options.</returns>
    /// <exception cref="InvalidOperationException">The context, its cluster or its user is not defined.</exception>
    /// <exception cref="NotSupportedException">The user authenticates in a way the client does not support.</exception>
    public KubernetesApiOptions ToOptions(string? context = null, TimeProvider? time = null)
    {
        string name = context ?? CurrentContext ?? throw new InvalidOperationException("The kubeconfig has no current context; name one.");
        if (!_contexts.TryGetValue(name, out KubeconfigContext? selected))
        {
            throw new InvalidOperationException($"The kubeconfig has no context '{name}'.");
        }
        if (!_clusters.TryGetValue(selected.Cluster, out (YamlMapping Value, string? Directory) cluster))
        {
            throw new InvalidOperationException($"The context '{name}' names the cluster '{selected.Cluster}', which the kubeconfig does not define.");
        }
        if (!_users.TryGetValue(selected.User, out (YamlMapping Value, string? Directory) user))
        {
            throw new InvalidOperationException($"The context '{name}' names the user '{selected.User}', which the kubeconfig does not define.");
        }

        string server = cluster.Value.Scalar("server") ?? throw new InvalidOperationException($"The cluster '{selected.Cluster}' has no server.");
        var authorities = new X509Certificate2Collection();
        if (cluster.Value.Scalar("certificate-authority-data") is { } caData)
        {
            authorities.ImportFromPem(Encoding.UTF8.GetString(Convert.FromBase64String(caData)));
        }
        else if (cluster.Value.Scalar("certificate-authority") is { } caFile)
        {
            authorities.ImportFromPemFile(Resolve(caFile, cluster.Directory));
        }
        bool insecure = (cluster.Value["insecure-skip-tls-verify"] as YamlScalar)?.AsBoolean() == true;
        if (insecure && authorities.Count > 0)
        {
            throw new InvalidOperationException($"The cluster '{selected.Cluster}' sets insecure-skip-tls-verify and a certificate authority, which kubectl refuses too: keep one.");
        }
        var options = new KubernetesApiOptions
        {
            Server = new Uri(server),
            CertificateAuthorities = authorities,
            InsecureSkipTlsVerify = insecure,
            TlsServerName = cluster.Value.Scalar("tls-server-name"),
            Proxy = cluster.Value.Scalar("proxy-url") is { } proxy ? new Uri(proxy) : null,
            Namespace = selected.Namespace,
            TimeProvider = time ?? TimeProvider.System,
        };
        return Authenticate(options, user.Value, user.Directory, selected.User, time);
    }

    private static KubernetesApiOptions Authenticate(KubernetesApiOptions options, YamlMapping user, string? directory, string name, TimeProvider? time)
    {
        if (user["auth-provider"] is YamlMapping provider)
        {
            throw new NotSupportedException($"The user '{name}' authenticates with the auth-provider '{provider.Scalar("name")}', which is not supported: use an exec credential plugin instead (kubelogin, gke-gcloud-auth-plugin, aws eks get-token).");
        }
        if (user.Scalar("username") is not null || user.Scalar("password") is not null)
        {
            throw new NotSupportedException($"The user '{name}' authenticates with a username and a password, which Kubernetes no longer supports.");
        }

        X509Certificate2? certificate = null;
        string? certificatePem = user.Scalar("client-certificate-data") is { } certData
            ? Encoding.UTF8.GetString(Convert.FromBase64String(certData))
            : user.Scalar("client-certificate") is { } certFile ? File.ReadAllText(Resolve(certFile, directory)) : null;
        string? keyPem = user.Scalar("client-key-data") is { } keyData
            ? Encoding.UTF8.GetString(Convert.FromBase64String(keyData))
            : user.Scalar("client-key") is { } keyFile ? File.ReadAllText(Resolve(keyFile, directory)) : null;
        if (certificatePem is not null)
        {
            if (keyPem is null)
            {
                throw new InvalidOperationException($"The user '{name}' has a client certificate and no client key.");
            }
            certificate = X509Certificate2.CreateFromPem(certificatePem, keyPem);
            if (OperatingSystem.IsWindows())
            {
                // SChannel does not take an ephemeral key: the certificate goes through PKCS#12 once.
                using X509Certificate2 ephemeral = certificate;
                certificate = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), null);
            }
        }

        // The file first, as client-go: it is read again, the token in the kubeconfig is not.
        IAccessTokenSource? token = null;
        if (user.Scalar("tokenFile") is { Length: > 0 } tokenFile)
        {
            token = new FileTokenSource(Resolve(tokenFile, directory), time);
        }
        else if (user.Scalar("token") is { Length: > 0 } value)
        {
            token = new StaticTokenSource(value);
        }
        else if (user["exec"] is YamlMapping exec)
        {
            token = new ExecCredentialSource(ReadPlugin(exec, directory, name), options, time);
        }

        return options with { ClientCertificate = certificate, Token = token, Impersonate = ReadImpersonation(user, name) };
    }

    // Read, or refused: a user whose `as` were dropped would act with all the rights of its own credentials.
    private static Impersonation? ReadImpersonation(YamlMapping user, string name)
    {
        string? uid = user.Scalar("as-uid");
        List<string>? groups = user["as-groups"] is { } listed ? Strings(listed, "as-groups", name) : null;
        Dictionary<string, IReadOnlyList<string>>? extra = null;
        if (user["as-user-extra"] is YamlMapping fields)
        {
            extra = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, YamlNode> field in fields.Entries)
            {
                extra[field.Key] = Strings(field.Value, "as-user-extra", name);
            }
        }
        if (user.Scalar("as") is not { Length: > 0 } impersonated)
        {
            return uid is null && groups is null && extra is null
                ? null
                : throw new InvalidOperationException($"The user '{name}' impersonates a uid, groups or extra fields without 'as': the API server refuses it.");
        }
        var impersonation = new Impersonation(impersonated, groups, extra) { Uid = uid };
        impersonation.Validate();
        return impersonation;
    }

    private static List<string> Strings(YamlNode node, string key, string name)
    {
        var values = new List<string>();
        foreach (YamlNode item in (node as YamlSequence)?.Items ?? [])
        {
            values.Add(item is YamlScalar scalar ? scalar.Value : throw new InvalidOperationException($"'{key}' of the user '{name}' holds something other than text."));
        }
        return values;
    }

    private static ExecPlugin ReadPlugin(YamlMapping exec, string? directory, string name)
    {
        string command = exec.Scalar("command") ?? throw new InvalidOperationException($"The exec plugin of the user '{name}' has no command.");
        // A relative command with a separator resolves against the kubeconfig's directory; a bare name is looked up
        // in PATH, as kubectl does.
        if (!Path.IsPathRooted(command) && (command.Contains('/') || command.Contains('\\')) && directory is not null)
        {
            command = Path.GetFullPath(Path.Combine(directory, command));
        }
        var arguments = new List<string>();
        if (exec["args"] is YamlSequence args)
        {
            foreach (YamlNode arg in args.Items)
            {
                arguments.Add(arg is YamlScalar scalar ? scalar.Value : throw new InvalidOperationException($"An argument of the exec plugin of '{name}' is not a scalar."));
            }
        }
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (exec["env"] is YamlSequence env)
        {
            foreach (YamlNode item in env.Items)
            {
                if (item is YamlMapping variable && variable.Scalar("name") is { } variableName)
                {
                    environment[variableName] = variable.Scalar("value") ?? "";
                }
            }
        }
        ExecInteractiveMode mode = exec.Scalar("interactiveMode") switch
        {
            null or "IfAvailable" => ExecInteractiveMode.IfAvailable,
            "Never" => ExecInteractiveMode.Never,
            "Always" => ExecInteractiveMode.Always,
            string other => throw new InvalidOperationException($"The exec plugin of '{name}' has an unknown interactiveMode '{other}'."),
        };
        return new ExecPlugin(command, arguments, environment,
            exec.Scalar("apiVersion") ?? "client.authentication.k8s.io/v1", mode,
            (exec["provideClusterInfo"] as YamlScalar)?.AsBoolean() == true);
    }

    private static string Resolve(string path, string? directory)
        => Path.IsPathRooted(path) || directory is null ? path : Path.GetFullPath(Path.Combine(directory, path));
}
