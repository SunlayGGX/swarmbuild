// main.cpp - calls every unit so nothing is optimized away.
#include <cstdio>

int unit_01();
int unit_02();
int unit_03();
int unit_04();
int unit_05();
int unit_06();
int unit_07();
int unit_08();
int unit_09();
int unit_10();
int unit_11();
int unit_12();
int unit_13();
int unit_14();
int unit_15();
int unit_16();
int unit_17();
int unit_18();
int unit_19();
int unit_20();
int unit_21();
int unit_22();
int unit_23();
int unit_24();

int main()
{
    long long total = 0;
    total += unit_01();
    total += unit_02();
    total += unit_03();
    total += unit_04();
    total += unit_05();
    total += unit_06();
    total += unit_07();
    total += unit_08();
    total += unit_09();
    total += unit_10();
    total += unit_11();
    total += unit_12();
    total += unit_13();
    total += unit_14();
    total += unit_15();
    total += unit_16();
    total += unit_17();
    total += unit_18();
    total += unit_19();
    total += unit_20();
    total += unit_21();
    total += unit_22();
    total += unit_23();
    total += unit_24();
    std::printf("swarmdemo checksum %lld\n", total);
    return 0;
}
