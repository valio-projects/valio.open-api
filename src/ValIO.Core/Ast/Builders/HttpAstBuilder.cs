using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Http;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;

namespace ValIO.Core.Ast.Builders;

/// <summary>
/// Построитель AST для HTTP специфичных узлов (language-agnostic, IR-based)
/// </summary>
public class HttpAstBuilder
{
    /// <summary>
    /// Строит HttpMethodNode из строки HTTP метода
    /// </summary>
    public HttpMethodNode BuildHttpMethod(string httpMethod)
    {
        var methodKind = httpMethod.ToUpperInvariant() switch
        {
            "GET" => HttpMethodKind.Get,
            "POST" => HttpMethodKind.Post,
            "PUT" => HttpMethodKind.Put,
            "DELETE" => HttpMethodKind.Delete,
            "PATCH" => HttpMethodKind.Patch,
            "HEAD" => HttpMethodKind.Head,
            "OPTIONS" => HttpMethodKind.Options,
            _ => throw new ArgumentException($"Unsupported HTTP method: {httpMethod}", nameof(httpMethod))
        };
        
        return new HttpMethodNode(methodKind);
    }
    
    /// <summary>
    /// Строит RouteNode из пути и path параметров
    /// </summary>
    public RouteNode BuildRoute(string path, IReadOnlyList<IrParameter> pathParameters, Func<IrType, TypeNode> buildType)
    {
        var pathParams = pathParameters.Select(p => BuildPathParameter(p, buildType)).ToImmutableList();
        return new RouteNode(path, pathParams);
    }
    
    /// <summary>
    /// Строит PathParameterNode из IrParameter
    /// </summary>
    public PathParameterNode BuildPathParameter(IrParameter param, Func<IrType, TypeNode> buildType)
    {
        var name = new IdentifierNode(param.Name);
        var type = buildType(param.Type);
        return new PathParameterNode(name, type);
    }
    
    /// <summary>
    /// Строит QueryParameterNode из IrParameter
    /// </summary>
    public QueryParameterNode BuildQueryParameter(IrParameter param, Func<IrType, TypeNode> buildType)
    {
        var name = new IdentifierNode(param.Name);
        var type = buildType(param.Type);
        return new QueryParameterNode(name, type, param.IsRequired);
    }
    
    /// <summary>
    /// Строит HeaderParameterNode из IrParameter
    /// </summary>
    public HeaderParameterNode BuildHeaderParameter(IrParameter param, Func<IrType, TypeNode> buildType)
    {
        var name = new IdentifierNode(param.Name);
        var type = buildType(param.Type);
        return new HeaderParameterNode(name, type, param.IsRequired);
    }
    
    /// <summary>Builds a request node using the same media classification as the IR consumers.</summary>
    /// <param name="requestBody">The selected request representation.</param>
    /// <param name="buildType">The language's mapping from IR to AST types.</param>
    /// <returns>The request node with the original content type and normalized encoding.</returns>
    public RequestBodyNode BuildRequestBody(IrRequestBody requestBody, Func<IrType, TypeNode> buildType)
    {
        var type = buildType(requestBody.Type);
        var kind = requestBody switch
        {
            { IsJson: true } => RequestBodyKind.Json,
            { IsMultipartFormData: true } => RequestBodyKind.MultipartFormData,
            { IsFormUrlEncoded: true } => RequestBodyKind.FormData,
            _ => RequestBodyKind.Raw
        };
        
        return new RequestBodyNode(type, kind, requestBody.ContentType, requestBody.IsRequired);
    }
    
    /// <summary>
    /// Строит ResponseTypeNode из IrResponse
    /// </summary>
    public ResponseTypeNode BuildResponseType(IrResponse response, Func<IrType, TypeNode> buildType)
    {
        if (response.Type == null)
            throw new ArgumentException("Response must have a type", nameof(response));
        
        var type = buildType(response.Type);
        var statusCode = int.TryParse(response.StatusCode, out var code) ? code : 200;
        var isSuccess = statusCode >= 200 && statusCode < 300;
        
        return new ResponseTypeNode(type, statusCode, isSuccess);
    }
}
