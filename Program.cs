using System.Collections.Concurrent;
using System.Reflection;

var resolver = AutoResolver.FromRules(typeof(CheckoutRules));

var cart = new ShoppingCart(Subtotal: 10_000m, TotalWeight: 2_500m);
var user = new User(IsPremium: false);

Console.WriteLine("=== Physical checkout ===");
var physicalCheckout = (PhysicalInvoice)resolver.Resolve(
    typeof(PhysicalInvoice),
    message => Console.WriteLine($"  {message}"),
    cart,
    user);
Console.WriteLine($"  Result: {physicalCheckout}");

Console.WriteLine();
Console.WriteLine("=== Digital checkout ===");
var digitalCheckout = (DigitalInvoice)resolver.Resolve(
    typeof(DigitalInvoice),
    message => Console.WriteLine($"  {message}"),
    cart,
    user);
Console.WriteLine($"  Result: {digitalCheckout}");

public sealed record User(bool IsPremium);

public sealed record ShoppingCart(decimal Subtotal, decimal TotalWeight);

public sealed record ShippingFee(decimal Amount);

public sealed record TaxedAmount(decimal Price);

public sealed record PhysicalInvoice(decimal TotalToPay);

public sealed record DigitalInvoice(decimal TotalToPay);

[AttributeUsage(AttributeTargets.Method)]
public sealed class AutoRuleAttribute : Attribute
{
    public AutoRuleAttribute(string? name = null)
    {
        Name = name;
    }

    public string? Name { get; }
}

public static class CheckoutRules
{
    [AutoRule]
    public static ShippingFee CalculateShippingFee(ShoppingCart cart, User user)
    {
        var fee = user.IsPremium ? 0m : (cart.TotalWeight / 1000m) * 500m;
        return new ShippingFee(fee);
    }

    [AutoRule]
    public static TaxedAmount CalculateTaxedAmount(ShoppingCart cart)
    {
        var tax = cart.Subtotal * 0.1m;
        return new TaxedAmount(cart.Subtotal + tax);
    }

    [AutoRule]
    public static PhysicalInvoice CreatePhysicalInvoice(TaxedAmount tax, ShippingFee ship)
        => new(tax.Price + ship.Amount);

    [AutoRule]
    public static DigitalInvoice CreateDigitalInvoice(TaxedAmount tax)
        => new(tax.Price);
}

public sealed class AutoResolver
{
    private readonly IReadOnlyDictionary<Type, RuleDefinition> rulesByOutputType;

    private AutoResolver(IReadOnlyDictionary<Type, RuleDefinition> rulesByOutputType)
    {
        this.rulesByOutputType = rulesByOutputType;
    }

    public static AutoResolver FromRules(params Type[] catalogTypes)
    {
        ArgumentNullException.ThrowIfNull(catalogTypes);

        var rules = new Dictionary<Type, RuleDefinition>();

        foreach (var catalogType in catalogTypes)
        {
            ArgumentNullException.ThrowIfNull(catalogType);

            var methods = catalogType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(method => method.GetCustomAttribute<AutoRuleAttribute>() is not null);

            foreach (var method in methods)
            {
                if (method.IsGenericMethodDefinition)
                {
                    throw new InvalidOperationException($"Rule method '{method.Name}' cannot be generic.");
                }

                var rule = RuleDefinition.Create(method);

                if (rules.TryGetValue(rule.OutputType, out var existingRule))
                {
                    throw new InvalidOperationException(
                        $"Multiple rules can produce '{DescribeType(rule.OutputType)}': " +
                        $"'{existingRule.Name}' and '{rule.Name}'.");
                }

                rules[rule.OutputType] = rule;
            }
        }

        return new AutoResolver(rules);
    }

    public object Resolve(Type targetType, params object[] inputs)
        => Resolve(targetType, log: null, inputs);

    public object Resolve(Type targetType, Action<string>? log, params object[] inputs)
        => ResolveAsync(targetType, log, inputs).GetAwaiter().GetResult();

    public T Resolve<T>(params object[] inputs)
        => (T)Resolve(typeof(T), inputs);

    public Task<object> ResolveAsync(Type targetType, params object[] inputs)
        => ResolveAsync(targetType, log: null, inputs);

    public async Task<object> ResolveAsync(Type targetType, Action<string>? log, params object[] inputs)
    {
        ArgumentNullException.ThrowIfNull(targetType);
        ArgumentNullException.ThrowIfNull(inputs);

        var planBuilder = new ResolutionPlanBuilder(rulesByOutputType, inputs);
        var plan = planBuilder.Build(targetType);
        var evaluator = new ResolutionPlanEvaluator(log);
        return await evaluator.EvaluateAsync(plan);
    }

    private static string DescribeType(Type type) => type.Name;

    private sealed class ResolutionPlanBuilder
    {
        private readonly IReadOnlyDictionary<Type, RuleDefinition> rulesByOutputType;
        private readonly IReadOnlyList<object> inputs;
        private readonly Dictionary<Type, ResolutionNode> nodeCache = new();

        public ResolutionPlanBuilder(IReadOnlyDictionary<Type, RuleDefinition> rulesByOutputType, IReadOnlyList<object> inputs)
        {
            this.rulesByOutputType = rulesByOutputType;
            this.inputs = inputs;
        }

        public ResolutionNode Build(Type targetType)
            => Build(targetType, new HashSet<Type>());

        private ResolutionNode Build(Type targetType, ISet<Type> visiting)
        {
            if (nodeCache.TryGetValue(targetType, out var cachedNode))
            {
                return cachedNode;
            }

            if (TryGetProvidedInput(targetType, out var providedInput))
            {
                var inputNode = new InputNode(targetType, providedInput);
                nodeCache[targetType] = inputNode;
                return inputNode;
            }

            if (!visiting.Add(targetType))
            {
                throw new InvalidOperationException($"Dependency cycle detected while planning '{DescribeType(targetType)}'.");
            }

            try
            {
                if (!rulesByOutputType.TryGetValue(targetType, out var rule))
                {
                    throw new InvalidOperationException(
                        $"No input or rule can produce '{DescribeType(targetType)}'.");
                }

                var dependencies = rule.Parameters
                    .Select(parameter => Build(parameter.ParameterType, visiting))
                    .ToArray();

                var ruleNode = new RuleNode(targetType, rule, dependencies);
                nodeCache[targetType] = ruleNode;
                return ruleNode;
            }
            finally
            {
                visiting.Remove(targetType);
            }
        }

        private bool TryGetProvidedInput(Type requestedType, out object value)
        {
            object? match = null;

            foreach (var candidate in inputs)
            {
                if (!requestedType.IsInstanceOfType(candidate))
                {
                    continue;
                }

                if (match is not null)
                {
                    throw new InvalidOperationException(
                        $"Multiple input objects can satisfy '{DescribeType(requestedType)}'.");
                }

                match = candidate;
            }

            if (match is null)
            {
                value = null!;
                return false;
            }

            value = match;
            return true;
        }
    }

    private sealed class ResolutionPlanEvaluator
    {
        private readonly Action<string>? log;
        private readonly ConcurrentDictionary<Type, Lazy<Task<object>>> valueCache = new();

        public ResolutionPlanEvaluator(Action<string>? log)
        {
            this.log = log;
        }

        public Task<object> EvaluateAsync(ResolutionNode node)
        {
            var lazyValue = valueCache.GetOrAdd(
                node.OutputType,
                _ => new Lazy<Task<object>>(
                    () => EvaluateCoreAsync(node),
                    LazyThreadSafetyMode.ExecutionAndPublication));

            return lazyValue.Value;
        }

        private async Task<object> EvaluateCoreAsync(ResolutionNode node)
        {
            switch (node)
            {
                case InputNode inputNode:
                    log?.Invoke($"Using input {DescribeType(inputNode.OutputType)}.");
                    return inputNode.Value;

                case RuleNode ruleNode:
                    var arguments = await Task.WhenAll(ruleNode.Dependencies.Select(EvaluateAsync));
                    log?.Invoke(
                        $"Executing rule {ruleNode.Rule.Name}: {FormatSignature(ruleNode.Rule)}");
                    return await ruleNode.Rule.InvokeAsync(arguments);

                default:
                    throw new InvalidOperationException($"Unsupported node type: {node.GetType().Name}");
            }
        }

        private static string FormatSignature(RuleDefinition rule)
        {
            var parameterList = string.Join(", ", rule.Parameters.Select(parameter => DescribeType(parameter.ParameterType)));
            return $"{DescribeType(rule.OutputType)} <- ({parameterList})";
        }
    }

    private abstract record ResolutionNode(Type OutputType);

    private sealed record InputNode(Type OutputType, object Value) : ResolutionNode(OutputType);

    private sealed record RuleNode(Type OutputType, RuleDefinition Rule, IReadOnlyList<ResolutionNode> Dependencies)
        : ResolutionNode(OutputType);

    private sealed class RuleDefinition
    {
        private RuleDefinition(
            string name,
            MethodInfo method,
            Type outputType,
            ParameterInfo[] parameters,
            bool returnsTask,
            PropertyInfo? taskResultProperty)
        {
            Name = name;
            Method = method;
            OutputType = outputType;
            Parameters = parameters;
            ReturnsTask = returnsTask;
            TaskResultProperty = taskResultProperty;
        }

        public string Name { get; }

        public MethodInfo Method { get; }

        public Type OutputType { get; }

        public ParameterInfo[] Parameters { get; }

        public bool ReturnsTask { get; }

        public PropertyInfo? TaskResultProperty { get; }

        public static RuleDefinition Create(MethodInfo method)
        {
            var attribute = method.GetCustomAttribute<AutoRuleAttribute>()
                ?? throw new InvalidOperationException($"Method '{method.Name}' is missing AutoRuleAttribute.");

            if (method.ReturnType == typeof(void) || method.ReturnType == typeof(Task))
            {
                throw new InvalidOperationException(
                    $"Rule method '{method.Name}' must return a value or Task<T>.");
            }

            var returnsTask = method.ReturnType.IsGenericType &&
                              method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>);

            var outputType = returnsTask
                ? method.ReturnType.GetGenericArguments()[0]
                : method.ReturnType;

            var taskResultProperty = returnsTask
                ? method.ReturnType.GetProperty(nameof(Task<object>.Result))
                : null;

            return new RuleDefinition(
                attribute.Name ?? method.Name,
                method,
                outputType,
                method.GetParameters(),
                returnsTask,
                taskResultProperty);
        }

        public async Task<object> InvokeAsync(object[] arguments)
        {
            var rawResult = Method.Invoke(obj: null, arguments)
                ?? throw new InvalidOperationException($"Rule '{Name}' returned null.");

            if (!ReturnsTask)
            {
                return rawResult;
            }

            var task = (Task)rawResult;
            await task.ConfigureAwait(false);

            return TaskResultProperty?.GetValue(rawResult)
                ?? throw new InvalidOperationException($"Async rule '{Name}' completed without a result.");
        }
    }
}
