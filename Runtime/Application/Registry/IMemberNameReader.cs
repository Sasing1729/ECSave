using System.Linq.Expressions;

namespace ECSave.Application.Registry
{
    internal interface IMemberNameReader
    {
        string ReadMemberPath(LambdaExpression expression);
    }
}
