using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class ServiceLogTests
{
    [TestMethod]
    public void ExceptionTextIsSingleLineBoundedAndIncludesInnerException()
    {
        var error = new IOException("outer\r\nproblem", new InvalidOperationException("inner\nproblem"));
        Assert.AreEqual("IOException: outer  problem -> InvalidOperationException: inner problem", ServiceLog.ExceptionText(error));
        var longText = ServiceLog.ExceptionText(new IOException(new string('x', 1000)));
        Assert.AreEqual(500, longText.Length);
        Assert.IsFalse(longText.Contains('\n'));
        Assert.IsFalse(longText.Contains('\r'));
    }
}
