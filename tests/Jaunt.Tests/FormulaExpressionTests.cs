using Jaunt;
using Xunit;

namespace Jaunt.Tests;

public sealed class FormulaExpressionTests
{
    [Theory]
    [InlineData("if(true; 10; 5)", "10")]
    [InlineData("if(0; 10; 5)", "5")]
    [InlineData("if('yes'; 10)", "10")]
    [InlineData("else(false; 10)", "10")]
    [InlineData("switch(1; 1:5; _:10)", "5")]
    [InlineData("switch('1'; 1:5; _:10)", "10")]
    [InlineData("switch(2; 1:5; _:10; 2:20)", "20")]
    [InlineData("switch(2; true ? 2 : 3 : 5; _:10)", "5")]
    [InlineData("switch(NaN; NaN:5; _:10)", "10")]
    public void ConditionsAndMatchesReturnValues(string source, string expected)
        => Assert.Equal(expected, LanguageTests.Eval(source));

    [Theory]
    [InlineData("if(false; 10)")]
    [InlineData("else(true; 10)")]
    [InlineData("switch(2; 1:5)")]
    public void MissingBranchYieldsUndefinedEvenWhenShadowed(string expression)
    {
        using var engine = new JsEngine();
        Assert.True(engine.Evaluate($"((undefined) => {expression})(123)").IsUndefined);
    }

    [Fact]
    public void ConditionalBranchesAreLazy()
        => Assert.Equal("10,2", LanguageTests.Eval("""
            let n = 0;
            const result = if(++n; 5 * ++n; missing());
            if(false; missing());
            else(true; missing());
            [result, n].join()
            """));

    [Fact]
    public void MatchEvaluatesInputOnceAndStopsAtFirstMatchingExpression()
        => Assert.Equal("20,1,2,3", LanguageTests.Eval("""
            const log = [];
            const mark = x => (log.push(x), x);
            const result = switch(mark(1) + 1;
                mark(2) - 1: missing();
                mark(3) - 1: 4 * 5;
                missing(): missing();
                _: missing());
            [result, ...log].join()
            """));

    [Theory]
    [InlineData("for(const p in {4: 8, 1: 9}; 2*p)", "[2,8]")]
    [InlineData("for(const x of [2, 3, 4]; 2*x)", "[4,6,8]")]
    [InlineData("for(p in {4: 8, 1: 9}; 2*p)", "[2,8]")]
    [InlineData("for(x of [2, 3, 4]; 2*x)", "[4,6,8]")]
    [InlineData("for([a, b] of [[2, 3], [4, 5]]; a * b)", "[6,20]")]
    [InlineData("for(const {n = 5} of [{n: 1}, {}]; n * 2)", "[2,10]")]
    [InlineData("for(x of [1, 2]; for(y of [x, x + 1]; x*y))", "[[1,2],[4,6]]")]
    [InlineData("for(const of of /a;b/.source; of)", "[\"a\",\";\",\"b\"]")]
    [InlineData("for(let x of new Set([3, 1, 3]); ++x)", "[4,2]")]
    [InlineData("for(const x of []; missing())", "[]")]
    [InlineData("for(const p in null; missing())", "[]")]
    public void LoopCollectsOneProjectionPerIteration(string source, string expected)
    {
        using var engine = new JsEngine();
        Assert.Equal(expected, engine.ToJsonString(engine.Evaluate(source)));
    }

    [Fact]
    public void LoopEvaluatesSourceOnceAndCreatesFreshLexicalBindings()
        => Assert.Equal("1,6,99,2,4", LanguageTests.Eval("""
            let calls = 0, sum = 0, x = 99;
            const values = () => (++calls, [2, 4]);
            const fns = for(const x of values(); (sum += x, () => x));
            [calls, sum, x, ...fns.map(f => f())].join()
            """));

    [Fact]
    public void OmittedConstIsLocalAndDoesNotChangeOrdinaryLoopTargets()
        => Assert.Equal("2,4,TypeError,9,10", LanguageTests.Eval("""
            'use strict';
            let x = 9;
            const out = for(x of [1, 2]; () => 2*x).map(f => f());
            try { for(x of [0]; ++x) } catch (e) { out.push(e.name); }
            out.push(x);
            for (x of [10]) out.push(x);
            out.join()
            """));

    [Fact]
    public void DestructuringDefaultsSeeOnlyInitializedBindingsOfThisIteration()
        => Assert.Equal("ReferenceError", LanguageTests.Eval("""
            try { for([x = y, y] of [[1, 2], []]; x) } catch (e) { e.name }
            """));

    [Fact]
    public void LoopResultReplacesItsSourceOnlyAfterProjection()
        => Assert.Equal("2,3", LanguageTests.Eval("""
            function collect(xs) {
                xs = for(const x of xs; x + xs[0]);
                return xs.join();
            }
            collect([1, 2])
            """));

    [Fact]
    public void ProjectionFailureClosesTheIterator()
        => Assert.Equal("true,failed", LanguageTests.Eval("""
            let closed = false;
            function* values() { try { yield 1; yield 2; } finally { closed = true; } }
            function fail() { throw 'failed'; }
            try { for(const x of values(); fail()) } catch (e) { [closed, e].join() }
            """));

    [Fact]
    public void FormulasComposeInSourcesTestsKeysAndResults()
        => Assert.Equal("5,20,7", LanguageTests.Eval("""
            const base = 1;
            for(const x of if(base > 0; [1, 2, 3]; []);
                switch(x + base;
                    if(base; 2; 0): x + 4;
                    (x > 1 ? 3 : 0): if(x === 2; x * 10; 0);
                    _: else(x < 3; x + 4))).join()
            """));

    [Fact]
    public void OrdinaryStatementsAndKeywordMethodsCanShareAScriptWithFormulas()
        => Assert.Equal("9", LanguageTests.Eval("""
            const o = { if(x) { return x; }, for(x) { return x; } };
            let sum = 0;
            for (let i = 0; i < 3; i++) {
                if (i) sum += o.if(i); else sum += 1;
            }
            for (const x of [1, 2]) sum += o.for(x);
            switch (sum) { case 7: sum += if(true; 2; 0); break; default: sum = -1; }
            sum
            """));

    [Fact]
    public void LiteralsCommentsAndTemplateTextKeepTheirDelimiters()
        => Assert.Equal("if(1;2):a;b", LanguageTests.Eval("""
            `if(1;2):${if(/[;:)]/.test(';') /* ;) */; 'a;b'; 'wrong')}`
            """));

    [Theory]
    [InlineData("if(true; 8)/2 + switch(1; 1:6)/3", "6")]
    [InlineData("let $$ = x => x + 1; $$(if(true; 4; 0))", "5")]
    [InlineData("if(true; x => x * 2; null)(3)", "6")]
    [InlineData("let x = 2; eval('for(n of [1,2]; x*n).join()')", "2,4")]
    [InlineData("Function('x', 'return switch(x; 2: 3; _: 0)')(2)", "3")]
    [InlineData("(x => for(n of x; if(n; 2*n; 0))).toString()", "x => for(n of x; if(n; 2*n; 0))")]
    [InlineData("({a: if(true; 4; 0), xs: for(x of [1, 2]; x + 1)}).xs.join()", "2,3")]
    public void ExpressionsWorkInJavaScriptContexts(string source, string expected)
        => Assert.Equal(expected, LanguageTests.Eval(source));

    [Fact]
    public void FormulasInDocumentFieldsAndObjectRoots()
    {
        using var engine = new JsEngine();
        Assert.Equal("{\"a\":4,\"xs\":[2,3]}", engine.ToJsonString(engine.Evaluate(
            "{a: if(true; 4; 0), xs: for(x of [1, 2]; x + 1)}")));
        Assert.Equal("{\"type\":\"panel\",\"value\":6}", engine.ToJsonString(engine.Evaluate(
            "panel { value: switch(3; 3: 2*3; _: 0) }")));
    }

    [Fact]
    public async Task AsyncArrowAssignmentKeepsRegexInsideTheCondition()
    {
        using var engine = new JsEngine();
        var result = await engine.EvaluateAsync("""
            let y;
            const test = async x => y = if(await /a;b/.test(x); 1; 0);
            test("a;b")
            """);
        Assert.Equal(1, result.AsInt32());
    }

    [Fact]
    public async Task FormulasKeepModuleAwaitAndTypeScriptContext()
    {
        using var engine = new JsEngine();
        var module = JsCompiler.CompileModule("""
            const xs: number[] = [1, 2];
            export const answer = for(x of xs; switch(await Promise.resolve(x); 1: 4; _: await Promise.resolve(5))).join();
            """, new JsCompileOptions { EnableTypeScript = true });
        Assert.True(module.HasTopLevelAwait);
        Assert.Equal("4,5", (await engine.LoadModuleAsync(module)).GetValue("answer").AsString());
    }

    [Fact]
    public void ProjectionsCanSuspendAndResumeInTheSurroundingGenerator()
        => Assert.Equal("1,2,10,20", LanguageTests.Eval("""
            function* project() { return for(x of [1, 2]; yield x); }
            const g = project();
            [g.next().value, g.next(10).value, ...g.next(20).value].join()
            """));

    [Theory]
    [InlineData("if(true;)")]
    [InlineData("if(true; 1; 2; 3)")]
    [InlineData("else(false; 1; 2)")]
    [InlineData("switch(1; 1)")]
    [InlineData("switch(1; _:2; _:3)")]
    [InlineData("for(const x of [1]; )")]
    [InlineData("for(const x = 1; x)")]
    [InlineData("for(x of [1]; )")]
    [InlineData("for(obj.x of [1]; x)")]
    [InlineData("for(const [let] of [[1]]; let)")]
    [InlineData("if(a; b; c) = 2")]
    [InlineData("async x => y = if(await /a;b/)")]
    public void MalformedFormulasFailAtCompileTime(string source)
        => Assert.Equal("SyntaxError", Assert.Throws<JsCompileException>(() => JsCompiler.CompileScript(source)).Code);
}
