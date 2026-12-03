using AcceptanceFormExtractor.Services;
using Xunit;

namespace AcceptanceFormExtractor.Tests;

public sealed class GuideAndCourseTests
{
    [Theory]
    [InlineData("Level Core Subjects Electives of Choice", true)]
    [InlineData("Electives of Choice Level Core Subjects", true)]
    [InlineData("Level Core Sub jects Elective of Choice", true)]
    [InlineData("Institution Correctional Unit Prison No Course Offered Subject Choices", false)]
    [InlineData("Core Subjects", false)]
    [InlineData("", false)]
    public void GuideRequiresDistinctPrintedCatalogHeadings(string text, bool expected)
    {
        Assert.Equal(expected, GuideVersionDetector.HasCatalogHeader(text));
    }

    [Theory]
    [InlineData("Work Place Literacy and Numeracy", "WPLN")]
    [InlineData("W P L N", "WPLN")]
    [InlineData("G3", "G3")]
    [InlineData("A-Level", "A LEVEL")]
    public void OfferedCourseKeepsItsReportGroup(string text, string expected)
    {
        Assert.Equal(expected, CourseOfferNormalizer.Code(text));
    }
}
