using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.TypeBox.Ast.Builders;
using ValIO.Generators.TypeScript.Valibot.Ast.Builders;

namespace ValIO.Generators.TypeScript.Validation;

/// <summary>
/// Создаёт стратегию валидации клиента по выбранной библиотеке. Единственное место,
/// где сопоставляется имя библиотеки с реализацией — остальной код работает через
/// <see cref="IClientValidationStrategy"/> и не зависит от конкретной библиотеки.
/// </summary>
internal static class ClientValidationStrategyFactory
{
    /// <summary>Configures a schema library and its optional client diagnostics.</summary>
    /// <param name="options">The current TypeScript configuration.</param>
    /// <returns>The configured strategy or a no-op strategy.</returns>
    public static IClientValidationStrategy Create(TypeScriptGenerationOptions? options) =>
        options?.ValidationLibrary switch
        {
            TypeScriptOptionIds.Validation.Zod3 =>
                new ZodValidationStrategy(new ZodSchemaExpressionBuilder(options.UuidFormat, detailedValidation: options.DetailedValidation), "zod")
                    { DetailedValidation = options.DetailedValidation },
            TypeScriptOptionIds.Validation.Zod4 =>
                new ZodValidationStrategy(new ZodSchemaExpressionBuilder(options.UuidFormat, options.ExactJsonNumbers,
                        options.DetailedValidation, allowLocalTime: options.UsesCalendarAdapter),
                    "zod/v4", options.ExactJsonNumbers) { DetailedValidation = options.DetailedValidation },
            TypeScriptOptionIds.Validation.Valibot =>
                new ValibotValidationStrategy(new ValibotAstBuilder(options.UuidFormat)) { DetailedValidation = options.DetailedValidation },
            TypeScriptOptionIds.Validation.TypeBox =>
                new TypeBoxValidationStrategy(new TypeBoxAstBuilder(options.UuidFormat)) { DetailedValidation = options.DetailedValidation },
            _ => NoneValidationStrategy.Instance
        };
}
