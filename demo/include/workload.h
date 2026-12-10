// workload.h - deliberately expensive templates so each translation unit takes a few seconds to compile.
#pragma once
#include <algorithm>
#include <array>
#include <format>
#include <map>
#include <numeric>
#include <regex>
#include <string>
#include <utility>
#include <variant>
#include <vector>

namespace workload
{
template <int N> struct Fib { static constexpr long long value = (Fib<N - 1>::value + Fib<N - 2>::value) % 1000003; };
template <> struct Fib<1> { static constexpr long long value = 1; };
template <> struct Fib<0> { static constexpr long long value = 0; };

template <int Seed, int... I>
constexpr std::array<long long, sizeof...(I)> table(std::integer_sequence<int, I...>)
{
    return { Fib<(I * 7 + Seed) % 300>::value... };
}

template <int Seed, int K> struct Shape
{
    double size = Seed * 0.5 + K;
    double area() const { return size * (K + 1); }
};

template <int Seed, class Seq> struct ShapesOf;
template <int Seed, int... K> struct ShapesOf<Seed, std::integer_sequence<int, K...>>
{
    using type = std::variant<Shape<Seed, K>...>;
};

template <int Seed> int run()
{
    constexpr auto fib = table<Seed>(std::make_integer_sequence<int, 300>{});
    using AnyShape = typename ShapesOf<Seed, std::make_integer_sequence<int, 24>>::type;

    std::vector<AnyShape> shapes;
    for (int i = 0; i < 24; ++i)
        shapes.push_back(std::visit([](auto s) -> AnyShape { return s; }, AnyShape{ std::in_place_index<0> }));

    double total = 0;
    for (auto& a : shapes)
        for (auto& b : shapes)
            total += std::visit([](const auto& x, const auto& y) { return x.area() - y.area() * 0.5; }, a, b);

    std::map<std::string, long long> words;
    std::regex number(std::format(R"((\d+)-{}-(\w+))", Seed));
    for (int i = 0; i < 64; ++i)
    {
        auto text = std::format("{}-{}-w{}", fib[i % fib.size()], Seed, i);
        std::smatch m;
        if (std::regex_match(text, m, number)) words[m[2].str()] += std::stoll(m[1].str());
    }
    auto sum = std::accumulate(words.begin(), words.end(), 0LL, [](long long acc, const auto& kv) { return acc + kv.second; });
    return static_cast<int>((sum + static_cast<long long>(total)) % 1000);
}
} // namespace workload
