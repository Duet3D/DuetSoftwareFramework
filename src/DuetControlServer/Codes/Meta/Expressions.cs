using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetAPI.Utility;
using DuetControlServer.Link;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Code = DuetControlServer.Commands.Code;

namespace DuetControlServer.Codes.Meta;

/// <summary>
/// Functionality for meta G-code expressions
/// </summary>
/// <param name="filter">Object model filter</param>
/// <param name="model">Object model</param>
/// <param name="linkInterface">Link interface</param>
public sealed class Expressions(Model.Filter filter, Model.ObjectModel model, LinkInterface linkInterface)
{
    /// <summary>
    /// Delegate for asynchronously resolving custom meta G-code fuctions
    /// </summary>
    /// <param name="channel">Code channel where this function is requested</param>
    /// <param name="functionName">Name of the function</param>
    /// <param name="arguments">Function arguments</param>
    /// <returns>Result value</returns>
    public delegate Task<object?> CustomAsyncFunctionResolver(CodeChannel channel, string functionName, object?[] arguments);

    /// <summary>
    /// Dictionary of custom meta G-code functions vs. async resolvers
    /// </summary>
    public Dictionary<string, CustomAsyncFunctionResolver> CustomFunctions { get; } = [];

    /// <summary>
    /// Try to get the last function from a string builder and if applicable a custom function handler
    /// </summary>
    /// <param name="lastExpression">Last full expression before the next round brace</param>
    /// <param name="lastFunction">Last function name</param>
    /// <param name="wantsCount">If the function name is prefixed with a #</param>
    /// <param name="fn">Asynchronous function handler if applicable</param>
    /// <returns>If any handler could be found</returns>
    private bool TryGetCustomFunction(string lastExpression, out string lastFunction, out bool wantsCount, [NotNullWhen(true)] out CustomAsyncFunctionResolver? fn)
    {
        // Read the last valid function
        int functionStart = lastExpression.Length;
        wantsCount = false;
        bool fnComplete = false;
        for (int i = lastExpression.Length - 1; i >= 0; i--)
        {
            char c = lastExpression[i];
            if (char.IsLetterOrDigit(c) || c == '.' || c == '_')
            {
                if (fnComplete)
                {
                    break;
                }
                functionStart = i;
            }
            else if (c == '#')
            {
                wantsCount = true;
                break;
            }
            else if (char.IsWhiteSpace(c))
            {
                fnComplete = true;
            }
            else
            {
                break;
            }
        }

        // Try to get the corresponding function
        lastFunction = lastExpression[functionStart..];
        return CustomFunctions.TryGetValue(lastFunction, out fn);
    }

    /// <summary>
    /// Text of the warning for an obsolete object model field, worded like the one from the firmware
    /// </summary>
    /// <param name="field">Path of the field as written in the expression</param>
    /// <returns>Warning text</returns>
    private static string ObsoleteFieldWarning(string field) => $"obsolete object model field {field} queried";

    /// <summary>
    /// Split a comma-separated expression
    /// </summary>
    /// <param name="expression">Expression to split</param>
    /// <returns>Expression items</returns>
    private static IEnumerable<string> SplitExpression(string expression)
    {
        int numCurlyBraces = 0, numSquareBraces = 0, numRoundBraces = 0;
        StringBuilder parsedExpression = new();
        bool inSingleQuotes = false, inDoubleQuotes = false;
        char lastC = '\0';
        for (int i = 0; i < expression.Length; i++)
        {
            char c = expression[i];
            if (inSingleQuotes)
            {
                if (lastC != '\'' && c == '\'')
                {
                    inSingleQuotes = false;
                }
                parsedExpression.Append(c);
            }
            else if (inDoubleQuotes)
            {
                parsedExpression.Append(c);
                if (c == '"')
                {
                    if (i + 1 < expression.Length && expression[i + 1] == '"')
                    {
                        // two double quotes inside a string stand for one, they do not end it
                        parsedExpression.Append('"');
                        i++;
                    }
                    else
                    {
                        inDoubleQuotes = false;
                    }
                }
            }
            else if (c == '\'')
            {
                inSingleQuotes = true;
                parsedExpression.Append(c);
            }
            else if (c == '"')
            {
                inDoubleQuotes = true;
                parsedExpression.Append(c);
            }
            else if (c == ',' && numCurlyBraces + numSquareBraces + numRoundBraces == 0)
            {
                yield return parsedExpression.ToString().Trim();
                parsedExpression.Clear();
            }
            else
            {
                switch (c)
                {
                    case '{':
                        numCurlyBraces++;
                        break;
                    case '}':
                        numCurlyBraces--;
                        break;
                    case '[':
                        numSquareBraces++;
                        break;
                    case ']':
                        numSquareBraces--;
                        break;
                    case '(':
                        numRoundBraces++;
                        break;
                    case ')':
                        numRoundBraces--;
                        break;
                }
                parsedExpression.Append(c);
            }
            lastC = c;
        }

        if (parsedExpression.Length > 0)
        {
            yield return parsedExpression.ToString().Trim();
        }
    }

    /// <summary>
    /// Checks if the given code contains any SBC object model fields
    /// </summary>
    /// <param name="code">Code to check</param>
    /// <returns>Whether the code contains any SBC object model fields</returns>
    /// <exception cref="CodeParserException">Failed to parse expression</exception>
    public bool ContainsSbcFields(Code code)
    {
        if (code.KeywordArgument is not null)
        {
            // echo command
            if (code.Keyword == KeywordType.Echo)
            {
                foreach (string expression in SplitExpression(code.KeywordArgument))
                {
                    if (ContainsSbcFields(expression))
                    {
                        return true;
                    }
                }
                return false;
            }

            // Conditional code
            if (code.Keyword != KeywordType.None)
            {
                return ContainsSbcFields(code.KeywordArgument);
            }
        }

        // Regular G/M/T-code
        foreach (CodeParameter parameter in code.Parameters)
        {
            if (parameter.IsExpression && ContainsSbcFields((string)parameter))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Checks if the given expression string contains any SBC object model fields
    /// </summary>
    /// <param name="expression">Expression to check</param>
    /// <returns>Whether the expressions contains any SBC object model fields</returns>
    /// <exception cref="CodeParserException">Failed to parse expression</exception>
    public bool ContainsSbcFields(string expression)
    {
        bool inQuotes = false, clearToken = false;
        StringBuilder lastExpression = new();
        foreach (char c in expression)
        {
            if (inQuotes)
            {
                inQuotes = (c != '"');
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (char.IsLetterOrDigit(c) || c == '.' || c == '_')
            {
                if (clearToken)
                {
                    lastExpression.Clear();
                    clearToken = false;
                }
                lastExpression.Append(c);
            }
            else if (!char.IsWhiteSpace(c))
            {
                if (lastExpression.Length > 0 && IsSbcExpression(lastExpression.ToString(), c == '('))
                {
                    return true;
                }
                lastExpression.Clear();
            }
            else
            {
                // Expressions may be "sin (3)" but in case we encounter "foo sin (3)"
                // we must make sure our parser does not read "foosin(3)" but only "sin(3)"
                clearToken = true;
            }
        }

        return lastExpression.Length > 0 && IsSbcExpression(lastExpression.ToString(), false);
    }

    /// <summary>
    /// Extracts all object model field paths referenced in the given expression string.
    /// The returned paths use dot-notation (e.g. "heat.heaters", "state.status").
    /// Both SBC and non-SBC OM fields are included so that any change to a referenced
    /// field triggers re-evaluation of the expression.
    /// </summary>
    /// <param name="expression">Expression to analyse</param>
    /// <returns>Set of field paths referenced in the expression</returns>
    public IReadOnlySet<string> ExtractFieldPaths(string expression)
    {
        // Strip bracketed index expressions first so that e.g. tools[0].current becomes tools.current
        StringBuilder stripped = new(expression.Length);
        int bracketDepth = 0;
        bool inQuotes = false;
        foreach (char c in expression)
        {
            if (inQuotes)
            {
                inQuotes = c != '"';
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == '[')
            {
                bracketDepth++;
            }
            else if (c == ']')
            {
                if (bracketDepth > 0) bracketDepth--;
            }
            else if (bracketDepth == 0)
            {
                stripped.Append(c);
            }
        }

        // Collect dot-separated identifier tokens — any token that starts with a letter and
        // contains at least one dot is treated as an OM field path to watch
        HashSet<string> result = [];
        StringBuilder token = new();
        bool clearToken = false;
        foreach (char c in stripped.ToString())
        {
            if (char.IsLetterOrDigit(c) || c == '.' || c == '_')
            {
                if (clearToken)
                {
                    token.Clear();
                    clearToken = false;
                }
                token.Append(c);
            }
            else if (char.IsWhiteSpace(c))
            {
                clearToken = true;
            }
            else
            {
                if (token.Length > 0)
                {
                    string t = token.ToString();
                    if (char.IsLetter(t[0]) && t.Contains('.'))
                    {
                        result.Add(t);
                    }
                    token.Clear();
                }
            }
        }

        if (token.Length > 0)
        {
            string t = token.ToString();
            if (char.IsLetter(t[0]) && t.Contains('.'))
            {
                result.Add(t);
            }
        }

        return result;
    }

    /// <summary>
    /// Checks if the given expression without indices is a SBC object model field
    /// </summary>
    /// <param name="expression">Expression without indices to check</param>
    /// <param name="isFunction">Expression is followed by an opening brace, check only if it is a custom function</param>
    /// <returns>Whether the given expression is a SBC object model field</returns>
    public bool IsSbcExpression(string expression, bool isFunction)
    {
        // Check for functions
        if (isFunction)
        {
            return CustomFunctions.ContainsKey(expression);
        }

        // Check for special variables
        if (expression == "iterations" || expression == "line")
        {
            return true;
        }

        // Strip bracketed index expressions (e.g. tools[0].current -> tools.current) before splitting
        StringBuilder strippedExpression = new(expression.Length);
        int bracketDepth = 0;
        foreach (char c in expression)
        {
            if (c == '[') bracketDepth++;
            else if (c == ']') { if (bracketDepth > 0) bracketDepth--; }
            else if (bracketDepth == 0) strippedExpression.Append(c);
        }

        // This walks the generated type descriptors, so it neither reads from nor instantiates the OM
        IModelObjectDescriptor descriptor = model.Descriptor;
        foreach (string pathItem in strippedExpression.ToString().Split('.'))
        {
            if (string.IsNullOrEmpty(pathItem))
            {
                return false;
            }

            ModelPropertyDescriptor? property = descriptor.FindProperty(pathItem, true);
            if (property is null)
            {
                return false;
            }

            if ((property.Flags & ModelPropertyFlags.SbcProperty) != 0)
            {
                return true;
            }

            if (property.ElementDescriptor is null)
            {
                // Reached a scalar or non-model item type; no SBC property found along this path
                break;
            }
            descriptor = property.ElementDescriptor;
        }
        return false;
    }

    /// <summary>
    /// Evaluate a conditional code
    /// </summary>
    /// <param name="code">Code holding expressions</param>
    /// <param name="evaluateAll">Whether all or only SBC fields are supposed to be evaluated</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Evaluation result or null</returns>
    public async Task<string?> EvaluateAsync(Code code, bool evaluateAll, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(code.KeywordArgument))
        {
            if (code.Keyword == KeywordType.Echo)
            {
                StringBuilder builder = new();
                foreach (string expression in SplitExpression(code.KeywordArgument))
                {
                    string result = await EvaluateExpressionToStringAsync(code, expression, !evaluateAll, false, cancellationToken);
                    if (builder.Length != 0)
                    {
                        builder.Append(' ');
                    }
                    builder.Append(result);
                }
                return builder.ToString();
            }

            if (code.Keyword == KeywordType.Abort)
            {
                string keywordArgument = code.KeywordArgument.Trim();
                return await EvaluateExpressionToStringAsync(code, keywordArgument, !evaluateAll, false, cancellationToken);
            }

            string keywordExpression;
            if (code.Keyword == KeywordType.Global || code.Keyword == KeywordType.Var || code.Keyword == KeywordType.Set)
            {
                // Get the actual expression
                int equalsIndex = code.KeywordArgument.IndexOf('=');
                keywordExpression = (equalsIndex >= 0) ? code.KeywordArgument[(equalsIndex + 1)..] : string.Empty;
            }
            else
            {
                // Condition equals the keyword argument
                keywordExpression = code.KeywordArgument;
            }

            // Evaluate SBC properties
            return await EvaluateExpressionToStringAsync(code, keywordExpression.Trim(), !evaluateAll, false, cancellationToken);
        }

        if (code.Parameters.Any(parameter => parameter.IsExpression))
        {
            List<CodeParameter> newParameters = [];
            foreach (CodeParameter parameter in code.Parameters)
            {
                if (parameter.IsExpression)
                {
                    string trimmedExpression = ((string)parameter).Trim();
                    string parameterValue = await EvaluateExpressionToStringAsync(code, trimmedExpression, !evaluateAll, !evaluateAll, cancellationToken);
                    if (!evaluateAll && !parameterValue.StartsWith('{') && !parameterValue.EndsWith('}'))
                    {
                        // Encapsulate fully expanded parameters so that plugins and RRF know it was an expression
                        parameterValue = '{' + parameterValue + '}';
                    }
                    newParameters.Add(new CodeParameter(parameter.Letter, parameterValue, false, false));
                }
                else
                {
                    newParameters.Add(parameter);
                }
            }

            lock (code)
            {
                code.Parameters = newParameters;
                code.ConvertDriverIds();
            }
        }
        return null;
    }

    /// <summary>
    /// Used only internally by the following function
    /// </summary>
    private static readonly object _nullResult = new();

    /// <summary>
    /// Convert an object to a string value
    /// </summary>
    /// <param name="obj">Object to convert</param>
    /// <param name="wantsCount">Whether the count or length is requested</param>
    /// <param name="encodeValues">Whether values are supposed to be encoded for further evaluation</param>
    /// <param name="code">Code requesting the conversion</param>
    /// <param name="isArrayElement">Whether the object is an element of an array</param>
    /// <returns>Converted object</returns>
    /// <exception cref="CodeParserException">Thrown on invalid request</exception>
    private string ObjectToString(object? obj, bool wantsCount, bool encodeValues, Code code, bool isArrayElement = false)
    {
        // Values to be evaluated again are written as expressions. Anything else is output, where arrays look like RRF prints them
        // and only their elements are quoted
        bool quoteValues = encodeValues || isArrayElement;
        char arrayStart = encodeValues ? '{' : '[';
        string arrayEnd(int length) => encodeValues ? ((length == 1) ? ",}" : "}") : "]";

        static string encodeString(string value)
        {
            return '"' + value.Replace("\"", "\"\"").Replace("'", "''") + '"';
        }

        if (obj is null)
        {
            return "null";
        }
        if (obj is bool boolValue)
        {
            return boolValue ? "true" : "false";
        }
        if (obj is char charValue)
        {
            return quoteValues ? $"'{charValue}'" : charValue.ToString();
        }
        if (obj is Enum)
        {
            // Enums are represented by their JSON value, which does not have to match the CLR name and is a number unless the enum has a string converter
            string jsonValue = JsonSerializer.Serialize(obj, JsonHelper.DefaultJsonOptions.GetTypeInfo(obj.GetType()));
            if (jsonValue.StartsWith('"'))
            {
                string jsonName = jsonValue.Trim('"');
                return quoteValues ? encodeString(jsonName) : jsonName;
            }
            return jsonValue;
        }
        if (obj is string stringValue)
        {
            if (wantsCount)
            {
                return stringValue.Length.ToString();
            }
            return encodeValues ? encodeString(stringValue) : (isArrayElement ? '"' + stringValue + '"' : stringValue);
        }
        if (obj is DriverId driverId)
        {
            return driverId.ToString();
        }
        if (obj is int intValue)
        {
            return intValue.ToString("G", CultureInfo.InvariantCulture);
        }
        if (obj is uint uintValue)
        {
            return uintValue.ToString("G", CultureInfo.InvariantCulture);
        }
        if (obj is float floatValue)
        {
            return floatValue.ToString("G", CultureInfo.InvariantCulture);
        }
        if (obj is long longValue)
        {
            return longValue.ToString("G", CultureInfo.InvariantCulture);
        }
        if (obj is DateTime dateTimeValue)
        {
            return encodeValues ? $"\"{dateTimeValue:s}\"" : dateTimeValue.ToString("s");
        }
        if (obj is IList list)
        {
            if (wantsCount)
            {
                return list.Count.ToString();
            }
            if (list.Count == 0)
            {
                return encodeValues ? "vector(0,0)" : "[]";
            }
        }
        if (obj is bool[] boolArray)
        {
            return arrayStart + string.Join(',', boolArray.Select(boolValue => boolValue ? "true" : "false")) + arrayEnd(boolArray.Length);
        }
        if (obj is char[] charArray)
        {
            return arrayStart + string.Join(',', charArray.Select(charValue => $"'{charValue}'")) + arrayEnd(charArray.Length);
        }
        if (obj is string[] stringArray)
        {
            return arrayStart + string.Join(',', stringArray.Select(stringValue => encodeString(stringValue))) + arrayEnd(stringArray.Length);
        }
        if (obj is DriverId[] driverIdArray)
        {
            return arrayStart + string.Join(',', driverIdArray.Select(driverIdValue => encodeString(driverIdValue.ToString()))) + arrayEnd(driverIdArray.Length);
        }
        if (obj is int[] intArray)
        {
            return arrayStart + string.Join(',', intArray.Select(intValue => intValue.ToString("G", CultureInfo.InvariantCulture))) + arrayEnd(intArray.Length);
        }
        if (obj is uint[] uintArray)
        {
            return arrayStart + string.Join(',', uintArray.Select(uintValue => uintValue.ToString("G", CultureInfo.InvariantCulture))) + arrayEnd(uintArray.Length);
        }
        if (obj is float[] floatArray)
        {
            return arrayStart + string.Join(',', floatArray.Select(floatValue => floatValue.ToString("G", CultureInfo.InvariantCulture))) + arrayEnd(floatArray.Length);
        }
        if (obj is long[] longArray)
        {
            return arrayStart + string.Join(',', longArray.Select(longValue => longValue.ToString("G", CultureInfo.InvariantCulture))) + arrayEnd(longArray.Length);
        }
        if (obj is object[] objectArray)
        {
            string arrayString = arrayStart + string.Join(',', objectArray.Select(objectValue => ObjectToString(objectValue, false, encodeValues, code, true))) + arrayEnd(objectArray.Length);
            if (arrayString.Length > Parsing.MetaExpressionParser.MaxStringLength)
            {
                throw new CodeParserException("string too long", code);
            }
            return arrayString;
        }
        if (!wantsCount && obj is IList)
        {
            throw new CodeParserException("missing array index", code);
        }
        if (obj.GetType().IsClass)
        {
            return "{object}";
        }
        return obj.ToString() ?? "null";
    }

    /// <summary>
    /// Evaluate expression(s), returning the resulting value (or the partially-substituted string when only SBC fields are replaced)
    /// </summary>
    /// <param name="code">Code holding the expression(s)</param>
    /// <param name="expression">Expression(s) to replace</param>
    /// <param name="onlySbcFields">Whether to replace only SBC fields</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Resulting value, or the partially-substituted expression</returns>
    /// <exception cref="CodeParserException">Failed to parse expression(s)</exception>
    /// <exception cref="OperationCanceledException">Code was cancelled</exception>
    public async Task<object?> EvaluateExpressionToValueAsync(Code code, string expression, bool onlySbcFields, CancellationToken cancellationToken = default)
    {
        int i = 0;

        // Eat a single-quoted char and append its content to the given builder instance
        void eatChar(StringBuilder builder)
        {
            builder.Append('\'');

            // Read char
            if (i < expression.Length)
            {
                builder.Append(expression[i++]);
            }
            else
            {
                throw new CodeParserException("Unterminated quotes", code);
            }

            // Check for terminating quote
            if (i < expression.Length && expression[i] == '\'')
            {
                builder.Append(expression[i++]);
            }
            else
            {
                throw new CodeParserException("Unterminated quotes", code);
            }
        }

        // Eat a double-quoted string and append its content to the given builder instance
        void eatString(StringBuilder builder)
        {
            builder.Append('"');
            while (i < expression.Length)
            {
                char c = expression[i++];
                builder.Append(c);

                if (c == '"')
                {
                    if (i >= expression.Length || expression[i] != '"')
                    {
                        // end of string
                        return;
                    }

                    // dealing with a double-quote
                    builder.Append('"');
                    i++;
                    continue;
                }
            }
            throw new CodeParserException("Unterminated quotes", code);
        }

        // Finish a token before appending it to the resulting expression
        async Task appendToken(StringBuilder result, StringBuilder lastToken)
        {
            string lastTokenValue = lastToken.ToString();
            lastToken.Clear();

            switch (lastTokenValue.Trim())
            {
                case "iterations":
                    if (code.File is null)
                    {
                        throw new CodeParserException("not executing a file", code);
                    }
                    result.Append(code.File.GetIterations(code));
                    break;

                case "line":
                    if (code.File is null)
                    {
                        throw new CodeParserException("not executing a file", code);
                    }
                    result.Append(code.LineNumber ?? 0);
                    break;

                default:
                    bool wantsCount = lastTokenValue.TrimStart().StartsWith('#');
                    string filterString = wantsCount ? lastTokenValue[1..].Trim() : lastTokenValue.Trim();
                    if (IsSbcExpression(filterString, false))
                    {
                        bool isObsolete;
                        using (await model.AccessReadOnlyAsync(cancellationToken))
                        {
                            if (filter.GetSpecific(filterString, true, out object? sbcField, out isObsolete))
                            {
                                string subResult = ObjectToString(sbcField, wantsCount, true, code);
                                result.Append(subResult);
                            }
                            else
                            {
                                isObsolete = false;
                                result.Append(lastTokenValue);
                            }
                        }

                        // The firmware warns about the obsolete fields it evaluates, so do the same for those that are resolved here
                        if (isObsolete)
                        {
                            await model.OutputAsync(MessageType.Warning, ObsoleteFieldWarning(filterString), cancellationToken);
                        }
                    }
                    else
                    {
                        result.Append(lastTokenValue);
                    }
                    break;
            }
        }

        // Evaluate a given expression to its final value. This function attempts to look up well-known values before asking RRF
        async Task<object?> getExpressionValue(string subExpression)
        {
            // Attempt to evaluate an atomic value and return the parsed result, returns null if that failed
            // Note that it returns _nullResult instead of null in case value is "null"
            object? attemptToEvaluate(string value)
            {
                string trimmedValue = value.Trim();

                // Check for well-known constants
                switch (trimmedValue)
                {
                    case "null":
                        return _nullResult;

                    case "true":
                        return true;
                    case "false":
                        return false;

                    case "iterations":
                        if (code.File is null)
                        {
                            throw new CodeParserException("not executing a file", code);
                        }
                        return code.File.GetIterations(code);
                    case "line":
                        if (code.LineNumber is null)
                        {
                            throw new CodeParserException("not executing a file", code);
                        }
                        return code.LineNumber;
                }

                // Check for character
                if (trimmedValue.StartsWith('\''))
                {
                    if (trimmedValue.Length != 3)
                    {
                        throw new CodeParserException("invalid character literal", code);
                    }
                    return trimmedValue[1];
                }

                // Check for valid string
                if (trimmedValue.StartsWith('"'))
                {
                    StringBuilder stringContent = new();
                    bool inQuotes = false;

                    char lastC = '\0';
                    foreach (char c in trimmedValue)
                    {
                        if (inQuotes)
                        {
                            if (c == '"')
                            {
                                inQuotes = false;
                            }
                            else if (lastC == '\'')
                            {
                                stringContent.Append(char.ToLower(c));
                            }
                            else if (c != '\'')
                            {
                                stringContent.Append(c);
                            }
                        }
                        else if (c == '"')
                        {
                            if (lastC == '"')
                            {
                                stringContent.Append('"');
                            }
                            inQuotes = true;
                        }
                        else
                        {
                            // Not an atomic string...
                            return null;
                        }
                        lastC = c;
                    }

                    if (inQuotes)
                    {
                        // Unterminated string...
                        return null;
                    }
                    return stringContent.ToString();
                }

                // Check for integer
                if (int.TryParse(trimmedValue, NumberStyles.Any, CultureInfo.InvariantCulture, out int intValue))
                {
                    return intValue;
                }

                // Check for float
                if (float.TryParse(trimmedValue, NumberStyles.Any, CultureInfo.InvariantCulture, out float floatValue))
                {
                    return floatValue;
                }

                // Not an atomic value...
                return null;
            }

            // Perform final expression evalution here
            object? evaluatedSubExpression = attemptToEvaluate(subExpression);
            if (evaluatedSubExpression is not null)
            {
                return (evaluatedSubExpression != _nullResult) ? evaluatedSubExpression : null;
            }

            // Don't return exceptions from cancelled codes
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await linkInterface.EvaluateExpressionAsync(code.Channel, subExpression, cancellationToken);
            }
            catch (CodeParserException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException();
            }
        }

        // Eat a sub-expression and evaluate SBC-only properties + custom functions where applicable
        async Task<string> eatExpression(char brace, bool raw = false)
        {
            // A stack overflow cannot be caught and would terminate the process
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                throw new CodeParserException(Parsing.ExpressionErrors.NestingTooDeep, code);
            }

            StringBuilder lastToken = new(), result = new();

            // Trimmed lastToken without its bracketed parts, extended as the token grows so that long index chains stay linear
            StringBuilder strippedToken = new();
            int strippedLength = 0, strippedDepth = 0;
            bool strippedStarted = false;
            void clearToken()
            {
                lastToken.Clear();
                strippedToken.Clear();
                strippedLength = 0;
                strippedDepth = 0;
                strippedStarted = false;
            }

            while (i < expression.Length)
            {
                char c = expression[i++];
                if (c == '\'')
                {
                    result.Append(lastToken);
                    eatChar(result);
                    clearToken();
                }
                else if (c == '"')
                {
                    result.Append(lastToken);
                    eatString(result);
                    clearToken();
                }
                else if (c == '(')
                {
                    bool isCustomFunction = TryGetCustomFunction(lastToken.ToString(), out string functionName, out bool wantsCount, out CustomAsyncFunctionResolver? fn);
                    string subExpression = await eatExpression(c, functionName == "exists");
                    if (isCustomFunction)
                    {
                        object? fnResult;
                        if (functionName == "exists")
                        {
                            // There may be valid properties that are null, so we need a special check for exists()
                            fnResult = await fn!(code.Channel, functionName, [subExpression]);
                        }
                        else
                        {
                            List<object?> arguments = [];
                            foreach (string arg in SplitExpression(subExpression))
                            {
                                object? argValue = await getExpressionValue(arg);
                                arguments.Add(argValue);
                            }
                            fnResult = await fn!(code.Channel, functionName, [.. arguments]);
                        }
                        result.Append(ObjectToString(fnResult, wantsCount, true, code));
                    }
                    else
                    {
                        result.Append(lastToken);
                        result.Append('(');
                        result.Append(subExpression);
                        result.Append(')');
                    }
                    clearToken();
                }
                else if (c == '[')
                {
                    lastToken.Append('[');
                    foreach (char tokenChar in lastToken.ToString(strippedLength, lastToken.Length - strippedLength))
                    {
                        if (!strippedStarted && char.IsWhiteSpace(tokenChar))
                        {
                            continue;
                        }
                        strippedStarted = true;

                        if (tokenChar == '[')
                        {
                            strippedDepth++;
                        }
                        else if (tokenChar == ']')
                        {
                            if (strippedDepth > 0)
                            {
                                strippedDepth--;
                            }
                        }
                        else if (strippedDepth == 0)
                        {
                            strippedToken.Append(tokenChar);
                        }
                    }
                    strippedLength = lastToken.Length;

                    string subExpression = await eatExpression(c);

                    // The token always ends in '[', which also rules out the special variables
                    if (IsSbcExpression(strippedToken.ToString() + '[', false))
                    {
                        object? evaluatedSubExpression = await getExpressionValue(subExpression);
                        if (evaluatedSubExpression is int intValue)
                        {
                            lastToken.Append(intValue);
                        }
                        else
                        {
                            throw new CodeParserException("Index value in square brackets must be of type integer", code);
                        }
                    }
                    else
                    {
                        lastToken.Append(subExpression);
                    }

                    lastToken.Append(']');
                }
                else if (c == '{')
                {
                    result.Append(lastToken);
                    result.Append('{');
                    result.Append(await eatExpression(c));
                    result.Append('}');
                    clearToken();
                }
                else if (c == ')' || c == ']' || c == '}')
                {
                    if (brace != '(' && c == ')')
                    {
                        throw new CodeParserException("Unexpected round bracket", code);
                    }
                    if (brace != '[' && c == ']')
                    {
                        throw new CodeParserException("Unexpected square bracket", code);
                    }
                    if (brace != '{' && c == '}')
                    {
                        throw new CodeParserException("Unexpected curly bracket", code);
                    }

                    if (raw)
                    {
                        result.Append(lastToken);
                    }
                    else
                    {
                        await appendToken(result, lastToken);
                    }
                    return result.ToString();
                }
                else if (char.IsLetterOrDigit(c) || c == '#' || c == '.' || c == '_' || char.IsWhiteSpace(c))
                {
                    lastToken.Append(c);
                }
                else
                {
                    await appendToken(result, lastToken);
                    clearToken();
                    result.Append(c);
                }
            }

            if (brace == '(')
            {
                throw new CodeParserException("Unterminated round bracket", code);
            }
            if (brace == '[')
            {
                throw new CodeParserException("Unterminated square bracket", code);
            }
            if (brace == '{')
            {
                throw new CodeParserException("Unterminated curly bracket", code);
            }

            if (raw)
            {
                result.Append(lastToken);
            }
            else
            {
                await appendToken(result, lastToken);
            }
            return result.ToString();
        }

        // Fast path: evaluate the whole expression on the SBC when possible, avoiding the firmware round-trip.
        // If anything in it cannot be resolved here, fall back to substituting SBC fields and forwarding the rest
        if (!onlySbcFields)
        {
            // Whole-mirror evaluation will be selected by the connection method (it is needed when sending G-codes directly over CAN-FD); off for now
            ExpressionContext context = new(this, () => code.File?.GetIterations(code), (int)(code.LineNumber ?? 0), filter, false);
            bool resolvedLocally;
            object? localResult;
            using (await model.AccessReadOnlyAsync(cancellationToken))
            {
                resolvedLocally = Parsing.MetaExpressionParser.TryEvaluate(expression, context, out localResult);
            }
            if (resolvedLocally)
            {
                foreach (string obsoleteField in context.ObsoleteFields)
                {
                    await model.OutputAsync(MessageType.Warning, ObsoleteFieldWarning(obsoleteField), cancellationToken);
                }
                return localResult;
            }
        }

        string expressionContent = await eatExpression('\0');
        if (onlySbcFields)
        {
            return expressionContent;
        }

        // Don't return exceptions from cancelled codes
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await linkInterface.EvaluateExpressionAsync(code.Channel, expressionContent, cancellationToken);
        }
        catch (CodeParserException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException();
        }
    }

    /// <summary>
    /// Evaluate expression(s) and return the result as a string
    /// </summary>
    /// <param name="code">Code holding the expression(s)</param>
    /// <param name="expression">Expression(s) to replace</param>
    /// <param name="onlySbcFields">Whether to replace only SBC fields</param>
    /// <param name="encodeResult">Whether the final result shall be encoded</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Result as a string</returns>
    /// <exception cref="CodeParserException">Failed to parse expression(s)</exception>
    /// <exception cref="OperationCanceledException">Code was cancelled</exception>
    public async Task<string> EvaluateExpressionToStringAsync(Code code, string expression, bool onlySbcFields, bool encodeResult, CancellationToken cancellationToken = default)
    {
        object? result = await EvaluateExpressionToValueAsync(code, expression, onlySbcFields, cancellationToken);
        return (onlySbcFields && result is string resultString) ? resultString : ObjectToString(result, false, encodeResult, code);
    }

    /// <summary>
    /// Evaluation context backing the SBC-side expression evaluator with the running code and the object model mirror
    /// </summary>
    /// <param name="owner">Owning expression evaluator (for SBC field detection)</param>
    /// <param name="iterationsProvider">Provides the current loop iteration count lazily (it errors outside a loop)</param>
    /// <param name="lineNumber">Current G-code line number</param>
    /// <param name="filter">Object model filter</param>
    /// <param name="evaluateAllObjectModelFields">Whether to resolve all object model fields and not just SBC-specific ones</param>
    internal sealed class ExpressionContext(Expressions owner, Func<int?> iterationsProvider, int lineNumber, Model.Filter filter, bool evaluateAllObjectModelFields) : Parsing.IExpressionEvaluationContext
    {
        /// <inheritdoc/>
        public int? Iterations => iterationsProvider();

        /// <inheritdoc/>
        public int LineNumber => lineNumber;

        /// <summary>
        /// Obsolete object model fields whose values were handed out. They are reported once the model lock has been released
        /// </summary>
        public List<string> ObsoleteFields { get; } = [];

        /// <inheritdoc/>
        public bool TryResolveIdentifier(string path, bool wantExists, bool wantArrayLength, out object? value)
        {
            value = null;
            if (wantExists)
            {
                if (wantArrayLength)
                {
                    return false;       // exists(#...) is forwarded for now
                }

                // var/param are owned by the firmware, so their existence cannot be determined here
                if (path is "var" or "param" || path.StartsWith("var.", StringComparison.Ordinal) || path.StartsWith("param.", StringComparison.Ordinal))
                {
                    return false;
                }

                // Default mode can only answer for SBC-rooted paths; the flag opts into the whole (non-live) mirror
                if (!evaluateAllObjectModelFields && !owner.IsSbcExpression(path, false))
                {
                    return false;
                }
                value = filter.GetSpecific(path, false, out _);
                return true;
            }

            // findSbcProperty restricts resolution to SBC-only fields unless the operator opts into the whole mirror
            if (!filter.GetSpecific(path, !evaluateAllObjectModelFields, out object? field, out bool isObsolete))
            {
                return false;
            }

            if (wantArrayLength)
            {
                // The count is read while the model lock is held and returned as an int, so it is safe afterwards
                switch (field)
                {
                    case string s:
                        value = s.Length;
                        break;
                    case ICollection collection:
                        value = collection.Count;
                        break;
                    default:
                        return false;   // not an array or string -> let the firmware handle it
                }
            }
            else if (field is null or bool or char or int or uint or long or ulong or float or double or string or DateTime)
            {
                // The value is used after the object model read lock is released, so only hand back immutable scalars.
                // Live collections and model objects are mutated in place by the SPI update task, so they are left to the
                // locked fallback path to substitute and format
                value = field;
            }
            else
            {
                return false;
            }

            if (isObsolete)
            {
                ObsoleteFields.Add(path);
            }
            return true;
        }

        /// <inheritdoc/>
        public bool TryCallFunction(string name, object?[] arguments, bool wantArrayLength, out object? value)
        {
            // Meta G-code functions are not implemented on the SBC yet, so forward them to the firmware
            value = null;
            return false;
        }
    }
}
